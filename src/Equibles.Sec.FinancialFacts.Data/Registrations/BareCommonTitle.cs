using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Extensions;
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
    /// extractor advances: earlier reads could store just "Common" from "Common Units".
    /// </summary>
    public const int ReadInFullVersion = 29;

    /// <summary>
    /// True when the whole title is that word, in any case. "Class A Common" or "Common (…)" leaves open what
    /// the listed security is.
    /// </summary>
    public static bool Is(string securityTitle) =>
        securityTitle != null
        && securityTitle.Trim().Equals("Common", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The live documents whose current capture the extractor can read an SEC cover from.
    /// Archived reports are excluded because archived extraction never writes live cover proof.
    /// </summary>
    public static IQueryable<Document> ReadableCovers(DbContext dbContext) =>
        ReadableCovers(dbContext.Set<Document>(), dbContext.Set<SecArchiveDocument>());

    /// <summary>
    /// The live documents whose current capture the extractor can read an SEC cover from.
    /// </summary>
    public static IQueryable<Document> ReadableCovers(
        IQueryable<Document> documents,
        IQueryable<SecArchiveDocument> archived
    ) => ReadableCoverCandidates(documents.ExcludeArchived(archived));

    private static IQueryable<Document> ReadableCoverCandidates(
        IQueryable<Document> liveDocuments
    ) =>
        liveDocuments.Where(document =>
            document.XbrlStatus == XbrlCaptureStatus.Captured
            && document.XbrlContentId != null
            && (document.XbrlType == null || document.XbrlType == XbrlType.InlineIxbrl)
            && (
                document.XbrlUncompressedSize == null
                || document.XbrlUncompressedSize <= Document.MaxParseableXbrlBytes
            )
            && document.AccessionNumber != null
            && document.AccessionNumber != ""
            && document.DocumentType != DocumentType.EsefAnnualReport
            && document.DocumentType != DocumentType.EsefReport
        );

    /// <summary>
    /// The stored rows with this title whose own live filing was read in full. Each row proves the title of its own
    /// issuer and symbol only, and only while the live document still holds the capture it was read from. A skipped
    /// extraction, or one of a capture since replaced, can advance the version without reading the cover, and an
    /// older captured live copy can still hold a different ending. Archived documents neither prove nor veto a live
    /// title.
    /// </summary>
    public static IQueryable<IssuerSecurityRegistration> ReadInFull(
        IQueryable<IssuerSecurityRegistration> registrations,
        DbContext dbContext
    ) => ReadInFull(registrations, dbContext.Set<Document>(), dbContext.Set<SecArchiveDocument>());

    /// <summary>
    /// The stored rows with this title whose own live filing was read in full.
    /// </summary>
    public static IQueryable<IssuerSecurityRegistration> ReadInFull(
        IQueryable<IssuerSecurityRegistration> registrations,
        IQueryable<Document> documents,
        IQueryable<SecArchiveDocument> archived
    )
    {
        var live = documents.ExcludeArchived(archived);
        var covers = ReadableCoverCandidates(live);
        return registrations.Where(row =>
            row.Title.Trim().ToLower() == "common"
            && row.AccessionNumber != null
            && row.FullTitleDocumentId != null
            && row.FullTitleXbrlContentId != null
            && covers.Any(document =>
                document.Id == row.FullTitleDocumentId
                && document.XbrlContentId == row.FullTitleXbrlContentId
                && document.AccessionNumber == row.AccessionNumber
                && document.EquityIssuerId == row.EquityIssuerId
                && document.XbrlFactsVersion >= ReadInFullVersion
            )
            && !live.Any(document =>
                document.AccessionNumber != null
                && document.AccessionNumber == row.AccessionNumber
                && document.EquityIssuerId == row.EquityIssuerId
                && document.XbrlStatus == XbrlCaptureStatus.Captured
                && document.XbrlFactsVersion < ReadInFullVersion
            )
        );
    }

    /// <summary>
    /// Restamping retains the filed kind even when the only matching line has stopped trading.
    /// </summary>
    public static async Task<
        HashSet<(Guid IssuerId, Guid SecurityId)>
    > SecuritiesTitledCommonInFull(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var matches = await MatchSecurities(dbContext, issuerIds, cancellationToken);
        return matches
            .Where(pair =>
                pair.Value is BareCommonTitleMatch.Active or BareCommonTitleMatch.NoActiveMatch
            )
            .Select(pair => pair.Key)
            .ToHashSet();
    }

    /// <summary>
    /// A new match needs a live US line carrying the proven symbol itself. Retired lines still
    /// count against uniqueness, and an active alias cannot establish a different symbol.
    /// </summary>
    public static async Task<
        Dictionary<(Guid IssuerId, Guid SecurityId), BareCommonTitleMatch>
    > MatchSecurities(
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
                    dbContext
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
                listing.Active,
            })
            .ToListAsync(cancellationToken);

        var matches = new Dictionary<(Guid, Guid), BareCommonTitleMatch>();
        var symbols = lines.GroupBy(line =>
            (line.EquityIssuerId, Symbol: TickerNormalizer.NormalizeIdentity(line.Ticker))
        );
        foreach (var symbol in symbols.Where(group => rows.Contains(group.Key)))
        {
            var carriers = symbol
                .Select(line => (line.EquityIssuerId, line.EquitySecurityId))
                .Distinct()
                .ToList();
            var match =
                carriers.Count > 1 ? BareCommonTitleMatch.SiblingVeto
                : symbol.Any(line => line.Active) ? BareCommonTitleMatch.Active
                : BareCommonTitleMatch.NoActiveMatch;
            foreach (var key in carriers.Where(key => match > matches.GetValueOrDefault(key)))
                matches[key] = match;
        }
        return matches;
    }
}

/// <summary>
/// Ordered by the strongest evidence for one security across all its proven symbols.
/// A unique symbol can establish the title even when another symbol is shared.
/// </summary>
public enum BareCommonTitleMatch
{
    MissingProof,
    SiblingVeto,
    NoActiveMatch,
    Active,
}
