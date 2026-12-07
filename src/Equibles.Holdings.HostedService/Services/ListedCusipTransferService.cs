using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Moves a fund's listed-CUSIP claims, and the positions stored through them, to the issuer that
/// lists the fund today.
/// </summary>
/// <remarks>
/// <para>
/// A listed-CUSIP claim is read once from the fails archive and recorded on the issuer that
/// carried the symbol that day; one CUSIP keeps its first owner. When the directory later lists
/// the symbol under the fund's own trust and retires the earlier listing, nothing moved the claim,
/// so every position filed under that CUSIP kept landing on the earlier issuer: the fund's page
/// showed no holders and its sponsor's page showed the fund's.
/// </para>
/// <para>
/// A claim moves only on stored facts, never a name or a ticker shape: the earlier issuer's
/// listing of the symbol is retired, is not its presentation, was never reference listed and
/// carries no delisting date (a listing that never was the security's market, not a fund that
/// closed and gave up its symbol); exactly one other issuer lists the exact symbol live, as a
/// reference listing that is not its presentation and holds no CUSIP of its
/// own; exactly one SEC fund series carries the symbol as a class ticker and belongs to that
/// issuer; and the claim's CUSIP carries an issuer number
/// (<see cref="Equibles.CommonStocks.Data.Helpers.CusipIdentity"/>) that issuer already holds in
/// a security, an alias or another claim.
/// </para>
/// <para>
/// The issuer number is what keeps a recycled symbol out. The earlier issuer can hold two claims
/// for one symbol: the fund's CUSIP and the CUSIP of the security that used the symbol before it,
/// its own stock included. Only the fund's shares an issuer number with the trust's other funds,
/// so the earlier security's positions stay where they are, as do a fund's whose trust holds no
/// CUSIP yet to compare with.
/// </para>
/// <para>
/// A fund is every admitted claim for one symbol, on however many earlier issuers. Its claims and
/// their positions move in one transaction under the CUSIP identity lock and every involved
/// issuer's lock, so an import between the two can never split one filer across issuers.
/// </para>
/// </remarks>
[Service]
public class ListedCusipTransferService
{
    /// <summary>What one pass moved, and what it had to leave behind.</summary>
    public sealed record Result(int Funds, int Claims, int Positions, int Occupied, int Failed = 0);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ListedCusipTransferService> _logger;

    public ListedCusipTransferService(
        IServiceScopeFactory scopeFactory,
        ILogger<ListedCusipTransferService> logger
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// The claims the rule admits. The filter narrows it to one symbol's claims, which is how a
    /// transfer re-reads its own fund once it holds the locks.
    /// </summary>
    /// <remarks>
    /// Staged so the retired-listing test, which only reads listings by symbol, cuts the claims
    /// down before the fund-series lookups run; the unstaged form evaluated those for every claim.
    /// </remarks>
    internal static IQueryable<ListedCusipTransferCandidate> BuildCandidateQuery(
        EquiblesFinancialDbContext dbContext,
        string listedTicker
    ) =>
        dbContext.Database.SqlQuery<ListedCusipTransferCandidate>(
            $"""
            WITH own AS MATERIALIZED (
                SELECT e."Id", e."EquityIssuerId", e."ListedTicker", e."Cusip"
                FROM "EquityListingCusipEvidence" AS e
                WHERE ({listedTicker}::text IS NULL OR e."ListedTicker" = {listedTicker}::text)
                  AND EXISTS (
                      SELECT 1 FROM "EquityListing" AS l
                      JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                      WHERE l."MarketCountryCode" = 'US' AND l."Ticker" = e."ListedTicker"
                        AND s."EquityIssuerId" = e."EquityIssuerId")
                  AND NOT EXISTS (
                      SELECT 1 FROM "EquityListing" AS l
                      JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                      WHERE l."MarketCountryCode" = 'US' AND l."Ticker" = e."ListedTicker"
                        AND s."EquityIssuerId" = e."EquityIssuerId"
                        AND (l."Active" OR l."WasReferenceListed" OR l."IsReferenceListed"
                             OR l."DelistedOn" IS NOT NULL
                             OR EXISTS (
                                 SELECT 1 FROM "EquityIssuerPresentation" AS p
                                 WHERE p."EquityListingId" = l."Id")))
            ), live AS MATERIALIZED (
                SELECT own."Id", own."EquityIssuerId", own."ListedTicker", own."Cusip",
                       lister."ToIssuerId"
                FROM own
                JOIN LATERAL (
                    SELECT min(s."EquityIssuerId"::text)::uuid AS "ToIssuerId",
                           count(DISTINCT s."EquityIssuerId") AS "Issuers",
                           bool_and(l."IsReferenceListed") AS "Reference",
                           bool_or(p."EquityListingId" = l."Id") AS "Presentation",
                           bool_or(s."Cusip" IS NOT NULL) AS "OwnCusip"
                    FROM "EquityListing" AS l
                    JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                    LEFT JOIN "EquityIssuerPresentation" AS p
                      ON p."EquityIssuerId" = s."EquityIssuerId"
                    WHERE l."MarketCountryCode" = 'US' AND l."Ticker" = own."ListedTicker"
                      AND l."Active" AND s."EquityIssuerId" <> own."EquityIssuerId"
                ) AS lister ON lister."Issuers" = 1 AND lister."Reference"
                    AND NOT coalesce(lister."Presentation", false) AND NOT lister."OwnCusip"
            )
            SELECT live."Id" AS "EvidenceId", live."EquityIssuerId" AS "FromIssuerId",
                   live."ToIssuerId", live."ListedTicker", live."Cusip"
            FROM live
            WHERE length(live."Cusip") >= 6
              AND (EXISTS (
                      SELECT 1 FROM "EquityListingCusipEvidence" AS held
                      WHERE held."EquityIssuerId" = live."ToIssuerId"
                        AND upper(left(held."Cusip", 6)) = upper(left(live."Cusip", 6)))
                   OR EXISTS (
                      SELECT 1 FROM "EquitySecurity" AS held
                      WHERE held."EquityIssuerId" = live."ToIssuerId"
                        AND upper(left(held."Cusip", 6)) = upper(left(live."Cusip", 6)))
                   OR EXISTS (
                      SELECT 1 FROM "EquityIssuerCusipAlias" AS held
                      WHERE held."EquityIssuerId" = live."ToIssuerId"
                        AND upper(left(held."Cusip", 6)) = upper(left(live."Cusip", 6))))
              AND (SELECT count(*) FROM "FundSeries" AS f
                   WHERE f."ClassTickers" @> ARRAY[live."ListedTicker"::text]) = 1
              AND EXISTS (
                      SELECT 1 FROM "FundSeries" AS f
                      WHERE f."ClassTickers" @> ARRAY[live."ListedTicker"::text]
                        AND f."EquityIssuerId" = live."ToIssuerId")
            ORDER BY live."EquityIssuerId", live."ListedTicker", live."Cusip"
            """
        );

    /// <summary>
    /// What a pass read before it took any lock: the admitted claims, the claims the listing
    /// issuers already hold for the same symbols, the positions filed under either's CUSIPs with
    /// another label, and how many issuers each involved issuer had absorbed.
    /// </summary>
    internal sealed record Survey(
        List<ListedCusipTransferCandidate> Candidates,
        List<ListedCusipTransferCandidate> Siblings,
        Dictionary<(Guid IssuerId, string ListedTicker), int> Strays,
        Dictionary<Guid, int> Merges
    );

    /// <summary>Moves every admitted fund and reports what moved.</summary>
    public async Task<Result> Transfer(CancellationToken cancellationToken) =>
        await Move(await Read(cancellationToken), cancellationToken);

    internal async Task<Survey> Read(CancellationToken cancellationToken)
    {
        List<ListedCusipTransferCandidate> candidates;
        List<ListedCusipTransferCandidate> siblings;
        Dictionary<Guid, int> merges;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            if (dbContext.Database.IsRelational())
                dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
            candidates = await BuildCandidateQuery(dbContext, null).ToListAsync(cancellationToken);
            // Read before the stray labels, never after: a merge this count misses committed later
            // than it, so the transfer's own count under the locks sees it and stands down.
            var issuerIds = candidates
                .SelectMany(claim => new[] { claim.FromIssuerId, claim.ToIssuerId })
                .Distinct()
                .ToArray();
            merges = (
                await dbContext
                    .Database.SqlQuery<Guid>(
                        $"""
                        SELECT m."SurvivingIssuerId" AS "Value" FROM "EquityIssuerMerge" AS m
                        WHERE m."SurvivingIssuerId" = ANY ({issuerIds})
                        """
                    )
                    .ToListAsync(cancellationToken)
            ).GroupBy(id => id).ToDictionary(survivor => survivor.Key, survivor => survivor.Count());
            var funds = candidates
                .Select(claim => (claim.ToIssuerId, claim.ListedTicker))
                .Distinct()
                .ToList();
            siblings = await ReadSiblings(
                dbContext,
                funds.Select(fund => fund.ToIssuerId).ToArray(),
                funds.Select(fund => fund.ListedTicker).ToArray(),
                cancellationToken
            );
        }
        var strays = await CountStrayLabels(candidates, siblings, cancellationToken);
        return new Survey(candidates, siblings, strays, merges);
    }

    internal async Task<Result> Move(Survey survey, CancellationToken cancellationToken)
    {
        var (candidates, siblings, strays, merges) = survey;
        var siblingIds = siblings.ToLookup(claim => claim.ListedTicker, claim => claim.EvidenceId);
        var funds = 0;
        var claims = 0;
        var positions = 0;
        var occupied = 0;
        var failed = 0;
        foreach (var fund in candidates.GroupBy(candidate => candidate.ListedTicker))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var issuerIds = fund.SelectMany(claim => new[] { claim.FromIssuerId, claim.ToIssuerId })
                .Distinct()
                .ToList();
            var stray = issuerIds.Sum(issuerId => strays.GetValueOrDefault((issuerId, fund.Key)));
            if (stray > 0)
            {
                occupied += stray;
                LogHeldBack(fund.Key, stray);
                continue;
            }
            // One scope per fund: a failed transfer leaves no tracked state for the next.
            await using var scope = _scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var stockRepo = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            // A large fund's move rewrites every index entry of its positions; under the default
            // command timeout it would roll back and retry on every cycle.
            if (dbContext.Database.IsRelational())
                dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
            (int Positions, int Occupied)? moved;
            try
            {
                moved = await TransferFund(
                    dbContext,
                    stockRepo,
                    [.. fund],
                    [.. siblingIds[fund.Key]],
                    issuerIds.Sum(issuerId => merges.GetValueOrDefault(issuerId)),
                    cancellationToken
                );
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One fund's lock timeout or deadlock with an import must not starve the funds
                // behind it; its transaction rolled back whole, so the next cycle retries it.
                failed++;
                _logger.LogWarning(
                    exception,
                    "Listed-CUSIP transfer: {ListedTicker} was not moved",
                    fund.Key
                );
                continue;
            }
            if (moved == null)
                continue;
            if (moved.Value.Occupied > 0)
            {
                occupied += moved.Value.Occupied;
                LogHeldBack(fund.Key, moved.Value.Occupied);
                continue;
            }
            funds++;
            claims += fund.Count();
            positions += moved.Value.Positions;
        }

        if (funds > 0)
            _logger.LogInformation(
                "Listed-CUSIP transfer: {Funds} fund(s) with {Claims} claim(s) moved to the issuer listing their symbol, {Positions} stored position(s) with them",
                funds,
                claims,
                positions
            );
        return new Result(funds, claims, positions, occupied, failed);
    }

    private static async Task<(int Positions, int Occupied)?> TransferFund(
        EquiblesFinancialDbContext dbContext,
        EquityIssuerRepository stockRepo,
        List<ListedCusipTransferCandidate> claims,
        HashSet<Guid> siblingsSeen,
        int mergesSeen,
        CancellationToken cancellationToken
    )
    {
        var toIssuerId = claims[0].ToIssuerId;
        var listedTicker = claims[0].ListedTicker;
        var issuerIds = claims
            .Select(claim => claim.FromIssuerId)
            .Append(toIssuerId)
            .Distinct()
            .ToArray();

        // The CUSIP identity lock comes before the issuer locks, the order every identity writer
        // takes them in. The issuers are locked in id order, as an import locks its batch, so the
        // pass and an import wait for each other and never deadlock on these rows.
        await using var transaction = await stockRepo.BeginCusipIdentityWrite(cancellationToken);
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT "Id" FROM "EquityIssuer" WHERE "Id" = ANY ({issuerIds})
            ORDER BY "Id" FOR NO KEY UPDATE
            """,
            cancellationToken
        );
        // The directory or the claims may have changed since the pass listed this fund.
        var current = await BuildCandidateQuery(dbContext, listedTicker)
            .ToListAsync(cancellationToken);
        if (
            current.Count != claims.Count
            || current.Any(claim => claim.ToIssuerId != toIssuerId)
            || !current
                .Select(claim => (claim.EvidenceId, claim.FromIssuerId))
                .ToHashSet()
                .SetEquals(claims.Select(claim => (claim.EvidenceId, claim.FromIssuerId)))
        )
            return null;
        // The stray labels were read outside the locks, and an issuer folded into one of these
        // since then may have brought a position under another label with it. A merge takes the
        // CUSIP identity lock and commits its audit row with its rows, so none is in flight here
        // and the count is exact; the next pass reads the fund again.
        var merges = await dbContext
            .Database.SqlQuery<int>(
                $"""
                SELECT count(*)::int AS "Value" FROM "EquityIssuerMerge" AS m
                WHERE m."SurvivingIssuerId" = ANY ({issuerIds})
                """
            )
            .SingleAsync(cancellationToken);
        if (merges != mergesSeen)
            return null;
        // So may a claim the listing issuer gained for the symbol: its CUSIP was not read either.
        var siblings = await ReadSiblings(
            dbContext,
            [toIssuerId],
            [listedTicker],
            cancellationToken
        );
        if (!siblings.Select(claim => claim.EvidenceId).ToHashSet().SetEquals(siblingsSeen))
            return null;

        var evidenceIds = claims.Select(claim => claim.EvidenceId).ToArray();
        var sources = claims
            .GroupBy(claim => claim.FromIssuerId)
            .Select(source =>
                (
                    FromIssuerId: source.Key,
                    Cusips: source.Select(claim => claim.Cusip.ToUpperInvariant()).ToArray()
                )
            )
            .ToList();
        // A fund moves whole or not at all: a position that cannot follow, because the listing
        // issuer already holds its key or it was stored with no label while the symbol was the
        // earlier issuer's presentation, would split its filer across two issuers and be filed
        // again under the listing issuer on replay. Checked before any write, so a fund held back
        // costs two indexed counts per cycle, not a rewrite that rolls back. Label and no label
        // are read separately so the index serves each.
        var blocked = 0;
        foreach (var (fromIssuerId, cusips) in sources)
        {
            blocked +=
                await CountBlocked(
                    dbContext,
                    fromIssuerId,
                    toIssuerId,
                    listedTicker,
                    cusips,
                    cancellationToken
                )
                + await CountBlocked(
                    dbContext,
                    fromIssuerId,
                    toIssuerId,
                    null,
                    cusips,
                    cancellationToken
                );
        }
        // The listing issuer's side of the same rule, for a label cleared since the survey: an
        // unlabelled position there under any of the symbol's CUSIPs would sit beside a moved one.
        blocked += await CountBlocked(
            dbContext,
            toIssuerId,
            toIssuerId,
            null,
            [.. claims.Concat(siblings).Select(claim => claim.Cusip.ToUpperInvariant()).Distinct()],
            cancellationToken
        );
        if (blocked > 0)
            return (0, blocked);
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "EquityListingCusipEvidence" SET "EquityIssuerId" = {toIssuerId}
            WHERE "Id" = ANY ({evidenceIds})
            """,
            cancellationToken
        );
        // Every filing type: a Schedule 13D/G row filed under the CUSIP names the same security.
        // A position keeps the CUSIP as its filer spelled it, so the match ignores case; a row
        // left behind for its spelling would be filed a second time under the listing issuer.
        // The label is matched with '=' so an index serves it. Nothing but the unique index guards
        // the write itself: a key the check above could not see, such as one two earlier issuers
        // both hold, fails the statement and rolls the whole fund back, where a filter would leave
        // that row behind. Manager legs hang on the position's id and travel with it.
        // A position still waiting for a price waited on the retired listing, which has none; its
        // retry ladder restarts so the repricing lane reads the listing issuer's series on its
        // next pass instead of sitting out a rung that could never have priced it.
        var dates = new List<DateOnly>();
        foreach (var (fromIssuerId, cusips) in sources)
        {
            dates.AddRange(
                await dbContext
                    .Database.SqlQuery<DateOnly>(
                        $"""
                        UPDATE "InstitutionalHolding" AS h SET "EquityIssuerId" = {toIssuerId},
                            "ValueRetryCount" = CASE WHEN h."ValuePending" THEN 0 ELSE h."ValueRetryCount" END,
                            "ValueLastRetryAt" = CASE WHEN h."ValuePending" THEN NULL ELSE h."ValueLastRetryAt" END
                        WHERE h."EquityIssuerId" = {fromIssuerId}
                          AND h."ListedTicker" = {listedTicker}
                          AND upper(h."Cusip") = ANY ({cusips})
                        RETURNING h."ReportDate" AS "Value"
                        """
                    )
                    .ToListAsync(cancellationToken)
            );
        }
        // The move and its rebuild intent commit together: once the positions sit under the
        // listing issuer, a retry cannot tell which quarters they left.
        await HoldingsRollupRefresher.MarkAumSnapshotsDirty(
            dbContext,
            dates.Distinct().ToList(),
            cancellationToken
        );
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        return (dates.Count, 0);
    }

    private void LogHeldBack(string listedTicker, int positions) =>
        _logger.LogWarning(
            "Listed-CUSIP transfer: {ListedTicker} stays, {Occupied} of its stored position(s) could not move with it",
            listedTicker,
            positions
        );

    // The claims a listing issuer already holds for a symbol it is about to receive. A filing can
    // report one fund under two CUSIPs, and the importer stores them as one position, so a moved
    // position meets whatever the listing issuer stored under the symbol's other CUSIPs.
    private static Task<List<ListedCusipTransferCandidate>> ReadSiblings(
        EquiblesFinancialDbContext dbContext,
        Guid[] toIssuerIds,
        string[] listedTickers,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Database.SqlQuery<ListedCusipTransferCandidate>(
                $"""
                SELECT e."Id" AS "EvidenceId", e."EquityIssuerId" AS "FromIssuerId",
                       e."EquityIssuerId" AS "ToIssuerId", e."ListedTicker", e."Cusip"
                FROM "EquityListingCusipEvidence" AS e
                JOIN unnest({toIssuerIds}::uuid[], {listedTickers}::text[]) AS fund(issuer, ticker)
                  ON e."EquityIssuerId" = fund.issuer AND e."ListedTicker" = fund.ticker
                """
            )
            .ToListAsync(cancellationToken);

    // Positions filed under a CUSIP claimed for a symbol that carry any label but that symbol, per
    // involved issuer and symbol. One on the earlier issuer would stay behind and be filed a second
    // time under the listing issuer on replay; one the listing issuer already holds, under a moved
    // CUSIP or another it claims for the symbol, would sit beside the moved position, and a
    // replay, which finds a stored position by its CUSIPs, would meet two and refuse the filing.
    // Either holds the fund back. No index reaches a CUSIP under an unknown label, so each issuer
    // is read once, outside the locks: an import writes the claim's label or the one a stored row
    // already carries, never a new stray one, and what can bring one in between, a merge into the
    // issuer or a new claim for the symbol, is read again under them.
    private async Task<Dictionary<(Guid IssuerId, string ListedTicker), int>> CountStrayLabels(
        List<ListedCusipTransferCandidate> candidates,
        List<ListedCusipTransferCandidate> siblings,
        CancellationToken cancellationToken
    )
    {
        var strays = new Dictionary<(Guid, string), int>();
        if (candidates.Count == 0)
            return strays;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        if (dbContext.Database.IsRelational())
            dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        var claimsByIssuer = candidates
            .SelectMany(claim =>
                new[] { (IssuerId: claim.FromIssuerId, claim), (IssuerId: claim.ToIssuerId, claim) }
            )
            .Concat(siblings.Select(claim => (IssuerId: claim.ToIssuerId, claim)))
            .GroupBy(pair => pair.IssuerId, pair => pair.claim);
        foreach (var issuer in claimsByIssuer)
        {
            var issuerId = issuer.Key;
            var claimed = issuer
                .Select(claim => (Cusip: claim.Cusip.ToUpperInvariant(), claim.ListedTicker))
                .Distinct()
                .ToList();
            var cusips = claimed.Select(claim => claim.Cusip).ToArray();
            var tickers = claimed.Select(claim => claim.ListedTicker).ToArray();
            var found = await dbContext
                .Database.SqlQuery<string>(
                    $"""
                    SELECT c.ticker AS "Value" FROM "InstitutionalHolding" AS h
                    JOIN unnest({cusips}::text[], {tickers}::text[]) AS c(cusip, ticker)
                      ON upper(h."Cusip") = c.cusip
                    WHERE h."EquityIssuerId" = {issuerId}
                      AND h."ListedTicker" IS DISTINCT FROM c.ticker
                    """
                )
                .ToListAsync(cancellationToken);
            foreach (var ticker in found.GroupBy(ticker => ticker))
            {
                strays[(issuerId, ticker.Key)] = ticker.Count();
            }
        }
        return strays;
    }

    // Under the locks: rows with the ticker's label block only where the listing issuer holds
    // the same key; rows with no label always block, since the move carries the ticker's label
    // only.
    private static Task<int> CountBlocked(
        EquiblesFinancialDbContext dbContext,
        Guid fromIssuerId,
        Guid toIssuerId,
        string listedTicker,
        string[] cusips,
        CancellationToken cancellationToken
    ) =>
        listedTicker == null
            ? dbContext
                .Database.SqlQuery<int>(
                    $"""
                    SELECT count(*)::int AS "Value" FROM "InstitutionalHolding" AS h
                    WHERE h."EquityIssuerId" = {fromIssuerId}
                      AND h."ListedTicker" IS NULL
                      AND upper(h."Cusip") = ANY ({cusips})
                    """
                )
                .SingleAsync(cancellationToken)
            : dbContext
                .Database.SqlQuery<int>(
                    $"""
                    SELECT count(*)::int AS "Value" FROM "InstitutionalHolding" AS h
                    WHERE h."EquityIssuerId" = {fromIssuerId}
                      AND h."ListedTicker" = {listedTicker}
                      AND upper(h."Cusip") = ANY ({cusips})
                      AND EXISTS (
                          SELECT 1 FROM "InstitutionalHolding" AS o
                          WHERE o."EquityIssuerId" = {toIssuerId}
                            AND o."InstitutionalHolderId" = h."InstitutionalHolderId"
                            AND o."ReportDate" = h."ReportDate"
                            AND o."ShareType" = h."ShareType"
                            AND o."OptionType" IS NOT DISTINCT FROM h."OptionType"
                            AND o."FilingType" = h."FilingType"
                            AND o."ListedTicker" = h."ListedTicker")
                    """
                )
                .SingleAsync(cancellationToken);
}

/// <summary>
/// One claim the transfer rule admits, with the issuer that lists its symbol today. Public and
/// unsealed because the proxy convention validates every type a SqlQuery materializes.
/// </summary>
public class ListedCusipTransferCandidate
{
    public Guid EvidenceId { get; set; }
    public Guid FromIssuerId { get; set; }
    public Guid ToIssuerId { get; set; }
    public string ListedTicker { get; set; }
    public string Cusip { get; set; }
}
