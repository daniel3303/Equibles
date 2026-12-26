using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Registrations;

/// <summary>
/// The registered title that is the one word "Common". It names a share only when the filing says nothing
/// more, so unlike every other title its meaning depends on having been read to its end.
/// </summary>
public static class BareCommonTitle
{
    /// <summary>
    /// The first extraction version that reads a cover title to its end. Keep this threshold fixed as the
    /// extractor advances: version 24 could still store just "Common" from "Common Units".
    /// </summary>
    public const int ReadInFullVersion = 25;

    /// <summary>
    /// True when the whole title is that word, in any case. "Class A Common" or "Common (…)" leaves open what
    /// the listed security is.
    /// </summary>
    public static bool Is(string securityTitle) =>
        securityTitle != null
        && securityTitle.Trim().Equals("Common", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The stored rows with this title whose own filing was read in full. Each row proves the title of its own
    /// issuer and symbol only. A skipped extraction can advance the version without reading the cover,
    /// and an older captured copy can still hold a different ending.
    /// </summary>
    public static IQueryable<IssuerSecurityRegistration> ReadInFull(
        IQueryable<IssuerSecurityRegistration> registrations,
        IQueryable<Document> documents
    ) =>
        registrations.Where(row =>
            row.Title.Trim().ToLower() == "common"
            && row.AccessionNumber != null
            && row.FullTitleDocumentId != null
            && documents.Any(document =>
                document.Id == row.FullTitleDocumentId
                && document.AccessionNumber != null
                && document.AccessionNumber == row.AccessionNumber
                && document.EquityIssuerId == row.EquityIssuerId
                && document.XbrlFactsVersion >= ReadInFullVersion
            )
            && !documents.Any(document =>
                document.AccessionNumber != null
                && document.AccessionNumber == row.AccessionNumber
                && document.EquityIssuerId == row.EquityIssuerId
                && document.XbrlStatus == XbrlCaptureStatus.Captured
                && document.XbrlFactsVersion < ReadInFullVersion
            )
        );

    /// <summary>
    /// A saved kind can outlive its cover. Only a current US symbol unique to one security
    /// of that issuer can bind the fully read title to the security.
    /// </summary>
    public static async Task<
        HashSet<(Guid IssuerId, Guid SecurityId)>
    > SecuritiesTitledCommonInFull(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return [];

        var rows = (
            await ReadInFull(
                    dbContext
                        .Set<IssuerSecurityRegistration>()
                        .AsNoTracking()
                        .Where(row => issuerIds.Contains(row.EquityIssuerId)),
                    dbContext.Set<Document>()
                )
                .Select(row => new { row.EquityIssuerId, row.TradingSymbol })
                .ToListAsync(cancellationToken)
        )
            .Select(row =>
                (row.EquityIssuerId, Symbol: TickerNormalizer.NormalizeIdentity(row.TradingSymbol))
            )
            .Where(row => row.Symbol != null)
            .ToHashSet();
        if (rows.Count == 0)
            return [];

        var provenIssuers = rows.Select(row => row.EquityIssuerId).Distinct().ToList();
        var lines = await dbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && provenIssuers.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new
            {
                listing.Security.EquityIssuerId,
                listing.EquitySecurityId,
                listing.Ticker,
            })
            .ToListAsync(cancellationToken);
        return lines
            .GroupBy(
                line =>
                    (line.EquityIssuerId, Symbol: TickerNormalizer.NormalizeIdentity(line.Ticker)),
                line => (line.EquityIssuerId, line.EquitySecurityId)
            )
            .Where(line => rows.Contains(line.Key))
            .Select(line => line.Distinct().ToList())
            .Where(carriers => carriers.Count == 1)
            .Select(carriers => carriers[0])
            .ToHashSet();
    }
}
