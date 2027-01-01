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
    /// A new match needs a live US line carrying the proven symbol itself. A proof under a symbol the security's own
    /// listing had before, or that a retired line still has, stands without one. A symbol another security of the issuer
    /// has or had proves neither (<see cref="UsSecuritySymbol.Shared"/>).
    /// </summary>
    public static async Task<
        Dictionary<(Guid IssuerId, Guid SecurityId), BareCommonTitleMatch>
    > MatchSecurities(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    ) => (await LoadProofs(dbContext, issuerIds, beforeStamp: false, cancellationToken)).Matches;

    /// <summary>
    /// What the proven rows of these issuers establish: the match of each security, and the rows that stand for the one
    /// security that ever had their symbol.
    /// </summary>
    /// <param name="beforeStamp">
    /// Goes by the proof a row records alone. The filing being read is stamped only after the write that asks.
    /// </param>
    internal static async Task<BareCommonTitleProofs> LoadProofs(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        bool beforeStamp,
        CancellationToken cancellationToken
    )
    {
        var proofs = new BareCommonTitleProofs([], []);
        if (issuerIds.Count == 0)
            return proofs;

        var filed = dbContext
            .Set<IssuerSecurityRegistration>()
            .AsNoTracking()
            .Where(row => issuerIds.Contains(row.EquityIssuerId));
        var proven = beforeStamp
            ? filed.Where(row =>
                row.Title.Trim().ToLower() == "common"
                && row.FullTitleDocumentId != null
                && row.FullTitleXbrlContentId != null
            )
            : ReadInFull(filed, dbContext);
        var rows = (
            await proven
                .Select(row => new
                {
                    row.Id,
                    row.EquityIssuerId,
                    row.TradingSymbol,
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(
            row =>
                (row.EquityIssuerId, Symbol: TickerNormalizer.NormalizeIdentity(row.TradingSymbol)),
            row => row.Id
        );
        if (rows.Count == 0)
            return proofs;

        var provenIssuers = rows.Select(row => row.Key.EquityIssuerId).Distinct().ToList();
        var symbols = await UsSecuritySymbol.Load(dbContext, provenIssuers, cancellationToken);
        var shared = UsSecuritySymbol.Shared(symbols);
        foreach (var held in symbols.Where(held => rows.Contains((held.IssuerId, held.Symbol))))
        {
            var isShared = shared.Contains((held.IssuerId, held.Symbol));
            var match =
                isShared ? BareCommonTitleMatch.SiblingVeto
                : held.Active ? BareCommonTitleMatch.Active
                : BareCommonTitleMatch.NoActiveMatch;
            var key = (held.IssuerId, held.SecurityId);
            if (match > proofs.Matches.GetValueOrDefault(key))
                proofs.Matches[key] = match;
            if (!isShared)
                proofs.UnsharedRows.UnionWith(rows[(held.IssuerId, held.Symbol)]);
        }
        return proofs;
    }
}

internal sealed record BareCommonTitleProofs(
    Dictionary<(Guid IssuerId, Guid SecurityId), BareCommonTitleMatch> Matches,
    HashSet<Guid> UnsharedRows
);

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
