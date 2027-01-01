using Equibles.InsiderTrading.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Repositories;

/// <summary>
/// The stored filings of an original ownership report and its amendments. An amendment states only
/// what it corrects, so a position read from one filing of them misses the other's holdings.
/// </summary>
public static class InsiderFilingFamilies
{
    /// <summary>
    /// The accessions of each filing's family, the filing itself included: its original, and every
    /// amendment that claims that original or, while the original is not stored, states the same
    /// original filing date.
    /// </summary>
    public static async Task<Dictionary<string, HashSet<string>>> Load(
        IQueryable<InsiderTransaction> transactions,
        IReadOnlyCollection<string> accessions,
        CancellationToken cancellationToken
    )
    {
        var families = accessions
            .Distinct()
            .ToDictionary(accession => accession, accession => new HashSet<string> { accession });
        if (families.Count == 0)
            return families;
        var wanted = families.Keys.ToList();
        // One read answers most filings: those that amend nothing and that nothing amends.
        var rows = await transactions
            .Where(row =>
                (wanted.Contains(row.AccessionNumber) && row.IsAmendment)
                || wanted.Contains(row.SupersededAccessionNumber)
            )
            .Select(row => new
            {
                row.AccessionNumber,
                row.SupersededAccessionNumber,
                row.OriginalFilingDate,
                row.FilingForm,
                row.InsiderOwnerId,
                row.EquityIssuerId,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        var amendments = rows.Where(row => families.ContainsKey(row.AccessionNumber)).ToList();

        var originals = families.Keys.ToDictionary(accession => accession, accession => accession);
        foreach (var row in amendments.Where(row => row.SupersededAccessionNumber != null))
            originals[row.AccessionNumber] = row.SupersededAccessionNumber;
        var claims = rows.Where(row => row.SupersededAccessionNumber != null)
            .Select(row => (row.AccessionNumber, Original: row.SupersededAccessionNumber))
            .ToList();
        var unread = originals
            .Values.Where(root => !families.ContainsKey(root))
            .Distinct()
            .ToList();
        if (unread.Count > 0)
        {
            var others = await transactions
                .Where(row => unread.Contains(row.SupersededAccessionNumber))
                .Select(row => new { row.AccessionNumber, row.SupersededAccessionNumber })
                .Distinct()
                .ToListAsync(cancellationToken);
            claims.AddRange(
                others.Select(row => (row.AccessionNumber, row.SupersededAccessionNumber))
            );
        }
        var claimants = claims.ToLookup(claim => claim.Original, claim => claim.AccessionNumber);
        foreach (var (accession, original) in originals)
        {
            families[accession].Add(original);
            families[accession].UnionWith(claimants[original]);
        }

        var unclaimed = amendments
            .Where(row =>
                originals[row.AccessionNumber] == row.AccessionNumber
                && row.OriginalFilingDate != null
            )
            .ToList();
        if (unclaimed.Count == 0)
            return families;
        var issuers = unclaimed.Select(row => row.EquityIssuerId).Distinct().ToList();
        var owners = unclaimed.Select(row => row.InsiderOwnerId).Distinct().ToList();
        var siblings = (
            await transactions
                .Where(row =>
                    issuers.Contains(row.EquityIssuerId)
                    && owners.Contains(row.InsiderOwnerId)
                    && row.IsAmendment
                    && row.SupersededAccessionNumber == null
                    && row.OriginalFilingDate != null
                )
                .Select(row => new
                {
                    row.AccessionNumber,
                    row.OriginalFilingDate,
                    row.FilingForm,
                    row.InsiderOwnerId,
                    row.EquityIssuerId,
                })
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToLookup(
            row => (row.InsiderOwnerId, row.EquityIssuerId, row.FilingForm, row.OriginalFilingDate),
            row => row.AccessionNumber
        );
        foreach (var row in unclaimed)
            families[row.AccessionNumber]
                .UnionWith(
                    siblings[
                        (
                            row.InsiderOwnerId,
                            row.EquityIssuerId,
                            row.FilingForm,
                            row.OriginalFilingDate
                        )
                    ]
                );
        return families;
    }

    /// <summary>
    /// What the rows of one family share among an owner's rows at an issuer: the original's accession,
    /// or the original filing date its amendments state while it is not stored.
    /// </summary>
    public static string KeyOf(InsiderTransaction row) =>
        row.SupersededAccessionNumber
        ?? (
            row is { IsAmendment: true, OriginalFilingDate: { } originalDate }
                ? FormattableString.Invariant($"{row.FilingForm} of {originalDate:yyyy-MM-dd}")
                : row.AccessionNumber ?? row.Id.ToString()
        );

    /// <summary>
    /// Whether the row is an amended trade that no original trade could be told for: it names a
    /// filing of its own family as the one it repeats, and its balance counts nowhere.
    /// </summary>
    public static bool IsUnresolved(InsiderTransaction row, IReadOnlySet<string> family) =>
        row.RepeatOfAccessionNumber != null
        && (
            row.RepeatOfAccessionNumber == row.SupersededAccessionNumber
            || family.Contains(row.RepeatOfAccessionNumber)
        );
}
