using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Registrations;

/// <summary>
/// The registered title to classify one US listing by, and what proves it. The row filed under the listing's current
/// symbol comes first, also when it is a "Common" not read to its end: it is the newer statement, and a proof held
/// elsewhere says nothing about how this one ends. Without such a row it is the title stored with the security.
/// </summary>
/// <param name="IsReadInFull">
/// For a bare "Common", whether it is proven to be the whole title; the second argument of
/// <c>StoredRegistrationTitle.Classify</c>. False for every other title, which needs no proof.
/// </param>
/// <param name="RegistrationId">The row filed under the listing's current symbol; null when there is none.</param>
/// <param name="Match">
/// What the issuer's proven rows say of the security as a whole. It can be a yes while this title is unproven.
/// </param>
public sealed record UsLineTitle(
    Guid EquityIssuerId,
    Guid EquitySecurityId,
    Guid EquityListingId,
    string Title,
    bool IsReadInFull,
    Guid? RegistrationId,
    BareCommonTitleMatch Match
)
{
    /// <summary>A bare "Common" that may be the start of a longer title, so it names no kind.</summary>
    public bool IsUnprovenCommon => !IsReadInFull && BareCommonTitle.Is(Title);

    /// <summary>
    /// Current-symbol rows can leave a class open even while the security still carries an older whole title.
    /// Limit the full selection to candidate issuers that actually have a bare row.
    /// </summary>
    public static async Task<HashSet<Guid>> LoadUnprovenCurrentCommonListings(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return [];

        var candidates = await dbContext
            .Set<IssuerSecurityRegistration>()
            .Where(row =>
                issuerIds.Contains(row.EquityIssuerId) && row.Title.Trim().ToLower() == "common"
            )
            .Select(row => row.EquityIssuerId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var titles = await Load(dbContext, candidates, cancellationToken);
        return titles
            .Values.Where(title => title.RegistrationId != null && title.IsUnprovenCommon)
            .Select(title => title.EquityListingId)
            .ToHashSet();
    }

    /// <summary>
    /// Every US listing of these issuers by its id, retired ones included. Proofs are read only for the issuers with a
    /// bare "Common" row, so a call over every issuer costs two queries and at most three small ones more.
    /// </summary>
    public static Task<Dictionary<Guid, UsLineTitle>> Load(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    ) => Load(dbContext, issuerIds, beforeStamp: false, cancellationToken);

    /// <summary>
    /// The one line of each security of these issuers that gives it its title, by security id: the company's main line,
    /// the only one whose cover writes a title to its security, or the only US line a security has. A security with
    /// several lines and not the main one is left out, since nothing says which of them its title came from.
    /// </summary>
    /// <param name="beforeStamp">
    /// Goes by the proof a row records alone, for the write of a filing that is stamped only afterwards.
    /// </param>
    public static async Task<Dictionary<Guid, UsLineTitle>> LoadForSecurities(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        bool beforeStamp,
        CancellationToken cancellationToken
    )
    {
        var lines = await Load(dbContext, issuerIds, beforeStamp, cancellationToken);
        if (lines.Count == 0)
            return [];
        var mainLines = await dbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .Where(issuer => issuerIds.Contains(issuer.Id))
            .Select(issuer => (Guid?)UsEquityDirectory.MainLine(issuer).Id)
            .ToHashSetAsync(cancellationToken);
        return lines
            .Values.GroupBy(line => line.EquitySecurityId)
            .Select(own =>
                own.FirstOrDefault(line => mainLines.Contains(line.EquityListingId))
                ?? (own.Skip(1).Any() ? null : own.First())
            )
            .Where(line => line != null)
            .ToDictionary(line => line.EquitySecurityId);
    }

    private static async Task<Dictionary<Guid, UsLineTitle>> Load(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        bool beforeStamp,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return [];
        var lines = await dbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new
            {
                listing.Id,
                listing.EquitySecurityId,
                listing.Security.EquityIssuerId,
                listing.Ticker,
                listing.Security.RegistrationTitle,
            })
            .ToListAsync(cancellationToken);
        var rows = (
            await dbContext
                .Set<IssuerSecurityRegistration>()
                .AsNoTracking()
                .Where(row => issuerIds.Contains(row.EquityIssuerId))
                .Select(row => new
                {
                    row.Id,
                    row.EquityIssuerId,
                    row.TradingSymbol,
                    row.Title,
                    row.FiledDate,
                    row.AccessionNumber,
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(row =>
            (row.EquityIssuerId, Symbol: TickerNormalizer.NormalizeIdentity(row.TradingSymbol))
        );
        var proofs = await BareCommonTitle.LoadProofs(
            dbContext,
            rows.SelectMany(filed => filed)
                .Where(row => BareCommonTitle.Is(row.Title))
                .Select(row => row.EquityIssuerId)
                .Distinct()
                .ToList(),
            beforeStamp,
            cancellationToken
        );

        return lines.ToDictionary(
            line => line.Id,
            line =>
            {
                var symbol = TickerNormalizer.NormalizeIdentity(line.Ticker);
                // Two spellings of one symbol go by the order the extraction replaces a row in.
                var row =
                    symbol == null
                        ? null
                        : rows[(line.EquityIssuerId, symbol)]
                            .OrderByDescending(filed => filed.FiledDate)
                            .ThenByDescending(
                                filed => filed.AccessionNumber,
                                StringComparer.Ordinal
                            )
                            .FirstOrDefault();
                var match = proofs.Matches.GetValueOrDefault(
                    (line.EquityIssuerId, line.EquitySecurityId)
                );
                var isProven =
                    row != null
                        ? proofs.UnsharedRows.Contains(row.Id)
                        : BareCommonTitle.Is(line.RegistrationTitle)
                            && match
                                is BareCommonTitleMatch.Active
                                    or BareCommonTitleMatch.NoActiveMatch;
                return new UsLineTitle(
                    line.EquityIssuerId,
                    line.EquitySecurityId,
                    line.Id,
                    row != null ? row.Title : line.RegistrationTitle,
                    isProven,
                    row?.Id,
                    match
                );
            }
        );
    }
}
