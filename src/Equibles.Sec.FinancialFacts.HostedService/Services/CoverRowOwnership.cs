using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Decides whether one copy of a filing's cover 12(b) row belongs to the issuer that stores the
/// copy. The answer reads the cover, SEC's ticker directory and which of the filing's own
/// registrants state a file number on their periodic covers; it never reads which copy was read
/// first, so under the same inputs at most one copy keeps an open row. A copy read under older
/// inputs (a file number not yet resolved, an earlier directory) can disagree with a later one, so
/// each read sends back the copies that disagree with it, and the copies settle on the owner the
/// inputs of the last read give. An input that changes after that read, such as a directory move,
/// is picked up only when one of the filing's copies is read again.
/// </summary>
internal static class CoverRowOwnership
{
    /// <summary>
    /// A row the cover names keeps that registrant. An open row (several registrants, no member
    /// naming one) goes to the cover registrant SEC's directory last listed its symbol under; a
    /// directory CIK the cover does not state is another company's reuse, not evidence, unless the
    /// cover names a co-registrant by a file number no known CIK files under, which that CIK may be
    /// (see <see cref="WithFileNumberCiks"/>). When the directory
    /// names none of them, a report carrying the filer's financial statements gives a member-less
    /// row to its filer CIK, the registrant those statements present; any other filing's filer CIK
    /// is only the first registrant listed, so the row goes to no one.
    /// </summary>
    /// <param name="directoryHolders">
    /// The CIKs SEC's directory listed the row's symbol under on its latest day showing it.
    /// </param>
    public static bool IsIssuersRow(
        ParsedSecurityListing listing,
        EquityIssuer issuer,
        CoverRegistrantSet coverRegistrants,
        IReadOnlyCollection<string> directoryHolders,
        bool carriesFinancialStatements
    )
    {
        if (listing.RegistrantCik != null)
            return XbrlFactExtractionService.FilesForIssuer(listing.RegistrantCik, issuer);
        if (listing.IsSoleCoRegistrantRow)
            return !XbrlFactExtractionService.FilesForIssuer(listing.FilerCik, issuer);
        // A row whose context names no usable CIK keeps the filing's own issuer, as before
        // contexts were read.
        if (!IsUsableCik(listing.FilerCik))
            return true;

        // Which holders are the cover's registrants is read from the cover alone, never from the
        // copy's own issuer: a copy that counted its own CIK while the filer's copy could not see it
        // would keep the row beside the filer's fallback. Only a co-registrant whose CIK stays
        // unknown lets any holder count, so an unrelated company reusing the symbol no longer takes
        // the row from the filer once the file number names that co-registrant's CIK.
        var named = directoryHolders
            .Where(holder =>
                coverRegistrants.NamesRegistrantWithoutCik
                || coverRegistrants.Ciks.Any(cik => SameCik(cik, holder))
            )
            .ToList();
        var issuers = named.Count(holder =>
            XbrlFactExtractionService.FilesForIssuer(holder, issuer)
        );
        if (named.Count > 0 && issuers == named.Count)
            return true;
        if (named.Count > 0 && issuers == 0)
            return false;

        return !listing.IsCoRegistrantRow
            && carriesFinancialStatements
            && XbrlFactExtractionService.FilesForIssuer(listing.FilerCik, issuer);
    }

    /// <summary>
    /// Gives each co-registrant the cover names by file number only the CIKs the caller resolved for
    /// that file number. A number stays unresolved when the caller could not resolve it, when it
    /// resolves to a CIK the cover already states, or when another number on the cover resolves to
    /// the same CIK: one company is never two of a cover's registrants, so either reading means a
    /// misstated number.
    /// </summary>
    /// <param name="ciksByFileNumber">
    /// For each file number exactly one of the filing's registrants states on its own periodic
    /// covers, that registrant's CIKs.
    /// </param>
    public static CoverRegistrantSet WithFileNumberCiks(
        CoverRegistrantSet cover,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> ciksByFileNumber
    )
    {
        var stated = cover
            .Ciks.Where(IsUsableCik)
            .Select(cik => cik.TrimStart('0'))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var candidates = cover
            .FileNumbersWithoutCik.Where(ciksByFileNumber.ContainsKey)
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(
                number => number,
                number =>
                    ciksByFileNumber[number]
                        .Where(IsUsableCik)
                        .Select(cik => cik.TrimStart('0'))
                        .Distinct(StringComparer.Ordinal)
                        .ToList(),
                StringComparer.Ordinal
            );
        var resolved = candidates
            .Where(candidate =>
                candidate.Value.Count > 0
                && !candidate.Value.Any(stated.Contains)
                && !candidates.Any(other =>
                    other.Key != candidate.Key && other.Value.Any(candidate.Value.Contains)
                )
            )
            .ToDictionary(
                candidate => candidate.Key,
                candidate => candidate.Value,
                StringComparer.Ordinal
            );
        return new()
        {
            Ciks = stated
                .Concat(resolved.Values.SelectMany(ciks => ciks))
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            FileNumbersWithoutCik = cover
                .FileNumbersWithoutCik.Where(number => !resolved.ContainsKey(number))
                .ToList(),
        };
    }

    /// <summary>True for an open row, the only kind <see cref="IsIssuersRow"/> asks SEC's directory about.</summary>
    public static bool NeedsDirectory(ParsedSecurityListing listing) =>
        listing.RegistrantCik == null
        && !listing.IsSoleCoRegistrantRow
        && IsUsableCik(listing.FilerCik);

    private static bool IsUsableCik(string cik) =>
        !string.IsNullOrEmpty(cik) && cik.All(char.IsAsciiDigit) && cik.TrimStart('0').Length > 0;

    private static bool SameCik(string first, string second) =>
        IsUsableCik(first) && IsUsableCik(second) && first.TrimStart('0') == second.TrimStart('0');
}
