using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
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
/// closed and gave up its symbol), unless the claim's dates prove it as below; exactly one other
/// issuer lists the exact symbol live, as a reference listing that is not its presentation
/// (again unless the dates prove it) and holds no CUSIP of its
/// own; exactly one SEC fund series carries the symbol and belongs to that issuer; and the
/// claim's CUSIP carries an issuer number
/// (<see cref="Equibles.CommonStocks.Data.Helpers.CusipIdentity"/>) that issuer holds.
/// </para>
/// <para>
/// The series is read from SEC's fund-class directory. That directory leaves out whole fund
/// families, so where no series carries the symbol there, the fund's own annual report decides:
/// exactly one series names the symbol as its exchange ticker in its newest N-CEN report, and the
/// listing issuer's CIK filed that report. A report is superseded within its registrant only, so
/// a series two registrants report for the same period has no newest report: it still counts
/// among the series naming the symbol, and proves nothing.
/// </para>
/// <para>
/// Either way a series that ended (<see cref="EndedFundSeries"/>) proves nothing: its last report
/// names the symbol for ever, while the listing can outlive the fund and the symbol pass to
/// another issuer's. Another issuer's ended series is left out of both lookups, so the live fund
/// that took the symbol speaks alone; the listing issuer's own still counts, since a claim beside
/// its closed fund and its successor could be either's.
/// </para>
/// <para>
/// A listing the earlier issuer once traded the symbol under (its presentation, a reference
/// listing, or one with a delisting date), or a symbol the listing issuer presents, leaves the
/// claim's owner in doubt: the claim may be the earlier holder's own security. Only the claim's
/// settlement dates (<see cref="EquityListingCusipEvidence.FirstSettledOn"/>) settle it: the claim
/// moves when its first date falls after every stretch stored facts give the earlier holder, that
/// is after the delisting date, after the last date of each claim the earlier issuer holds for the
/// symbol under another issuer number, and on or after the listing issuer's recorded symbol start.
/// A claim without dates or a recorded boundary stays, as does a claim that overlaps the earlier stretch; a CUSIP of
/// another number on the earlier issuer's own listing of the symbol has no dates, so it always
/// leaves the stretch undated. Every other proof below still applies.
/// </para>
/// <para>
/// An ended fund's own claim goes home. Where an ended series carried the symbol, a claim whose
/// earlier issuer's listing is as above moves to the issuer whose fund that series was, its
/// fund-directory owner or the one issuer holding the CIK that filed its last annual report,
/// when that issuer's listing of the symbol was its product (reference listed once, or given a
/// delisting date), none of its listings of the symbol trades or holds a CUSIP, and none of its
/// live series carries the symbol. A claim whose dates fall wholly within the series' life
/// (<see cref="EndedFundSeries.EndOf"/>) traded under the symbol only while the ended fund did,
/// so it goes home from an issuer that lists the symbol live, or from a listing held in doubt, and
/// to a listing still held live after its fund ended. A guarded source requires disjoint dates
/// from every competing issuer number under the symbol. A claim two issuers prove moves to neither.
/// </para>
/// <para>
/// The issuer number is what keeps a recycled symbol out. The earlier issuer can hold two claims
/// for one symbol: the fund's CUSIP and the CUSIP of the security that used the symbol before it,
/// its own stock included. Only the fund's shares an issuer number with the trust's other funds,
/// so the earlier security's positions stay where they are. The listing issuer holds a number
/// through a security, an alias or another claim, or, for a trust whose every claim was recorded
/// elsewhere, through N-PORT: other funds' reports name a claimed CUSIP of that number with the
/// LEI of its issuer. The number is the listing issuer's only when every LEI reported for any
/// claimed CUSIP of it is one the listing issuer alone gives as its own, in N-CEN or in its own
/// N-PORT reports, and two reporting registrants say so; one CUSIP of the number given another
/// registrant's LEI, or one nobody states, as after a fund moved between trusts, leaves the
/// whole number unproven. Two claims that merely share a number prove nothing:
/// two notes of one bank corroborate each other and neither is the fund's. However the number
/// is held, a claim whose own CUSIP a report gives a LEI that is not the listing issuer's alone
/// stays: a sibling can prove the number, never overrule what is reported of the claim itself.
/// The proof is of the issuer, not of the order securities used a symbol in: where the symbol
/// passed from the listing issuer's earlier fund to another issuer's, the earlier fund's claim
/// is the one that moves.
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
    /// Staged so each test cuts the claims down before the next, dearer one runs: the
    /// retired-listing test reads listings by symbol, the fund-series lookups run for the few
    /// claims left, and N-PORT is read last, by exact CUSIP, for those claims' own CUSIPs and
    /// for the claimed CUSIPs of issuer numbers the listing issuer does not hold. The N-PORT
    /// tests depend on the claim, its number and the issuer alone, never on another candidate,
    /// so a fund's re-read under the locks answers as the pass did. CIKs are compared without
    /// leading zeros: the directory may store them padded and the SEC data sets do not. A
    /// filing collected for a tracked issuer carries no registrant CIK, so where that issuer
    /// has several CIKs its filer is unknown: it counts as no reporter and its series LEI as one
    /// nobody states. Holdings keep the CUSIP as filed, so each claimed CUSIP is looked up in
    /// every spelling of its letters' case, which the CUSIP index serves. N-PORT holdings are
    /// read inside a grouped lateral, one index read per CUSIP: joined flat, the planner may
    /// prefer one scan of the whole holdings table.
    /// </remarks>
    internal static IQueryable<ListedCusipTransferCandidate> BuildCandidateQuery(
        EquiblesFinancialDbContext dbContext,
        string listedTicker,
        EndedFunds ended
    ) =>
        dbContext.Database.SqlQuery<ListedCusipTransferCandidate>(
            $"""
            WITH own AS MATERIALIZED (
                SELECT e."Id", e."EquityIssuerId", e."ListedTicker", e."Cusip", e."FirstSettledOn",
                       e."LastSettledOn", upper(left(e."Cusip", 6)) AS "IssuerNumber",
                       guard."Live", guard."HeldBack",
                       e."FirstSettledOn" <= e."LastSettledOn"
                       AND e."FirstSettledOn" > coalesce(guard."DelistedOn", '-infinity'::date)
                       AND (peers."Securities" = 0
                            OR (peers."Dated" AND e."FirstSettledOn" > peers."Through")) AS "After",
                       (guard."DelistedOn" IS NOT NULL OR peers."Through" IS NOT NULL) AS "HasEarlierEnd",
                       (peers."Securities" = 0
                        OR (peers."Dated" AND e."LastSettledOn" < peers."From")) AS "BeforePeers"
                FROM "EquityListingCusipEvidence" AS e
                CROSS JOIN LATERAL (
                    SELECT count(*) AS "Listings", bool_or(l."Active") AS "Live",
                           bool_or(l."WasReferenceListed" OR l."IsReferenceListed"
                                   OR l."DelistedOn" IS NOT NULL
                                   OR EXISTS (
                                       SELECT 1 FROM "EquityIssuerPresentation" AS p
                                       WHERE p."EquityListingId" = l."Id")) AS "HeldBack",
                           max(l."DelistedOn") AS "DelistedOn"
                    FROM "EquityListing" AS l
                    JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                    WHERE l."MarketCountryCode" = 'US' AND l."Ticker" = e."ListedTicker"
                      AND s."EquityIssuerId" = e."EquityIssuerId"
                ) AS guard
                CROSS JOIN LATERAL (
                    SELECT count(*) AS "Securities",
                           coalesce(bool_and(coalesce(peer."From" <= peer."Through", false)), true) AS "Dated",
                           min(peer."From") AS "From", max(peer."Through") AS "Through"
                    FROM (
                        SELECT o."FirstSettledOn" AS "From", o."LastSettledOn" AS "Through"
                        FROM "EquityListingCusipEvidence" AS o
                        WHERE o."EquityIssuerId" = e."EquityIssuerId"
                          AND o."ListedTicker" = e."ListedTicker"
                          AND upper(left(o."Cusip", 6)) <> upper(left(e."Cusip", 6))
                        UNION ALL
                        SELECT NULL::date, NULL::date
                        FROM "EquityListing" AS l
                        JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                        WHERE l."MarketCountryCode" = 'US' AND l."Ticker" = e."ListedTicker"
                          AND s."EquityIssuerId" = e."EquityIssuerId"
                          AND upper(left(s."Cusip", 6)) <> upper(left(e."Cusip", 6))
                    ) AS peer
                ) AS peers
                WHERE ({listedTicker}::text IS NULL OR e."ListedTicker" = {listedTicker}::text)
                  AND guard."Listings" > 0
            ), live AS MATERIALIZED (
                SELECT own."Id", own."EquityIssuerId", own."ListedTicker", own."Cusip",
                       own."IssuerNumber", lister."ToIssuerId",
                       nullif(ltrim(issuer."Cik", '0'), '') AS "ToCik"
                FROM own
                JOIN LATERAL (
                    SELECT min(s."EquityIssuerId"::text)::uuid AS "ToIssuerId",
                           count(DISTINCT s."EquityIssuerId") AS "Issuers",
                           bool_and(l."IsReferenceListed") AS "Reference",
                           coalesce(bool_or(p."EquityListingId" = l."Id"), false) AS "Presentation",
                           bool_or(s."Cusip" IS NOT NULL) AS "OwnCusip",
                           max(start."StartsOn") AS "SymbolStart"
                    FROM "EquityListing" AS l
                    JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                    LEFT JOIN "EquityIssuerPresentation" AS p
                      ON p."EquityIssuerId" = s."EquityIssuerId"
                    LEFT JOIN "EquityListingSymbolStart" AS start
                      ON start."EquityListingId" = l."Id" AND start."Ticker" = l."Ticker"
                    WHERE l."MarketCountryCode" = 'US' AND l."Ticker" = own."ListedTicker"
                      AND l."Active" AND s."EquityIssuerId" <> own."EquityIssuerId"
                ) AS lister ON lister."Issuers" = 1 AND lister."Reference" AND NOT lister."OwnCusip"
                JOIN "EquityIssuer" AS issuer ON issuer."Id" = lister."ToIssuerId"
                WHERE length(own."Cusip") >= 6 AND NOT own."Live"
                  AND ((NOT own."HeldBack" AND NOT lister."Presentation")
                       OR (own."After"
                           AND (own."HasEarlierEnd" OR lister."SymbolStart" IS NOT NULL)
                           AND own."FirstSettledOn"
                               >= coalesce(lister."SymbolStart", '-infinity'::date)))
            ), fund AS MATERIALIZED (
                SELECT live."Id", live."EquityIssuerId", live."ListedTicker", live."Cusip",
                       live."IssuerNumber", live."ToIssuerId", live."ToCik"
                FROM live
                CROSS JOIN LATERAL (
                    SELECT count(*) AS "Series",
                           count(*) FILTER (
                               WHERE f."EquityIssuerId" = live."ToIssuerId") AS "Listed",
                           min(f."SeriesId") AS "SeriesId"
                    FROM "FundSeries" AS f
                    WHERE f."ClassTickers" @> ARRAY[live."ListedTicker"::text]
                      AND NOT (coalesce(f."SeriesId" = ANY ({ended.SeriesIds}::text[]), false)
                               AND f."EquityIssuerId" IS DISTINCT FROM live."ToIssuerId")
                ) AS directory
                LEFT JOIN LATERAL (
                    SELECT count(DISTINCT r."SeriesId") AS "Series",
                           bool_and(
                               ltrim(r."RegistrantCik", '0') = live."ToCik"
                               AND NOT EXISTS (
                                   SELECT 1 FROM "NCenFundReport" AS twin
                                   WHERE twin."SeriesId" = r."SeriesId"
                                     AND NOT twin."IsSuperseded" AND twin."Id" <> r."Id"
                                     AND twin."ReportEndingPeriod" = r."ReportEndingPeriod")
                           ) AS "Listed",
                           min(r."SeriesId") AS "SeriesId"
                    FROM "NCenFundExchangeListing" AS x
                    JOIN "NCenFundReport" AS r ON r."Id" = x."FundReportId"
                    WHERE x."Ticker" = live."ListedTicker"
                      AND NOT r."IsSuperseded" AND r."SeriesId" <> ''
                      AND NOT (r."SeriesId" = ANY ({ended.SeriesIds}::text[])
                               AND ltrim(r."RegistrantCik", '0') IS DISTINCT FROM live."ToCik")
                      AND NOT EXISTS (
                          SELECT 1 FROM "NCenFundReport" AS newer
                          WHERE newer."SeriesId" = r."SeriesId" AND NOT newer."IsSuperseded"
                            AND newer."ReportEndingPeriod" > r."ReportEndingPeriod")
                ) AS report ON directory."Series" = 0
                WHERE ((directory."Series" = 1 AND directory."Listed" = 1)
                       OR (directory."Series" = 0 AND report."Series" = 1 AND report."Listed"))
                  AND NOT coalesce(
                      coalesce(directory."SeriesId", report."SeriesId") = ANY ({ended.SeriesIds}::text[]),
                      false)
            ), home AS MATERIALIZED (
                SELECT own."Id", own."EquityIssuerId", own."ListedTicker", own."Cusip",
                       own."IssuerNumber", issuer."Id" AS "ToIssuerId",
                       nullif(ltrim(issuer."Cik", '0'), '') AS "ToCik"
                FROM own
                JOIN unnest(
                         {ended.HomeTickers}::text[], {ended.HomeIssuerIds}::uuid[],
                         {ended.HomeEnds}::date[])
                     AS ended(ticker, issuer, ends)
                  ON ended.ticker = own."ListedTicker" AND ended.issuer <> own."EquityIssuerId"
                JOIN "EquityIssuer" AS issuer ON issuer."Id" = ended.issuer
                CROSS JOIN LATERAL (
                    SELECT coalesce(own."FirstSettledOn" <= own."LastSettledOn"
                                    AND own."LastSettledOn" <= ended.ends, false) AS "During"
                ) AS dated
                WHERE length(own."Cusip") >= 6
                  AND ((dated."During" AND own."BeforePeers")
                       OR (NOT own."Live" AND NOT own."HeldBack"))
                  AND EXISTS (
                      SELECT 1 FROM "EquityListing" AS l
                      JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                      WHERE l."MarketCountryCode" = 'US' AND l."Ticker" = own."ListedTicker"
                        AND s."EquityIssuerId" = issuer."Id"
                        AND (l."WasReferenceListed" OR l."DelistedOn" IS NOT NULL))
                  AND NOT EXISTS (
                      SELECT 1 FROM "EquityListing" AS l
                      JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                      WHERE l."MarketCountryCode" = 'US' AND l."Ticker" = own."ListedTicker"
                        AND s."EquityIssuerId" = issuer."Id"
                        AND (s."Cusip" IS NOT NULL OR (l."Active" AND NOT dated."During")))
            ), destined AS MATERIALIZED (
                SELECT fund."Id", fund."EquityIssuerId", fund."ListedTicker", fund."Cusip",
                       fund."IssuerNumber", fund."ToIssuerId", fund."ToCik"
                FROM fund
                UNION ALL
                SELECT home."Id", home."EquityIssuerId", home."ListedTicker", home."Cusip",
                       home."IssuerNumber", home."ToIssuerId", home."ToCik"
                FROM home
            ), numbered AS MATERIALIZED (
                SELECT fund."Id", fund."EquityIssuerId", fund."ListedTicker", fund."Cusip",
                       fund."IssuerNumber", fund."ToIssuerId", fund."ToCik",
                       (EXISTS (
                           SELECT 1 FROM "EquityListingCusipEvidence" AS held
                           WHERE held."EquityIssuerId" = fund."ToIssuerId"
                             AND upper(left(held."Cusip", 6)) = fund."IssuerNumber")
                        OR EXISTS (
                           SELECT 1 FROM "EquitySecurity" AS held
                           WHERE held."EquityIssuerId" = fund."ToIssuerId"
                             AND upper(left(held."Cusip", 6)) = fund."IssuerNumber")
                        OR EXISTS (
                           SELECT 1 FROM "EquityIssuerCusipAlias" AS held
                           WHERE held."EquityIssuerId" = fund."ToIssuerId"
                             AND upper(left(held."Cusip", 6)) = fund."IssuerNumber")) AS "Held"
                FROM destined AS fund
            ), peer AS MATERIALIZED (
                SELECT DISTINCT need."IssuerNumber", upper(e."Cusip") AS "Cusip"
                FROM (
                    SELECT DISTINCT "IssuerNumber" FROM numbered
                    WHERE NOT "Held" AND "ToCik" IS NOT NULL
                ) AS need
                JOIN "EquityListingCusipEvidence" AS e
                  ON upper(left(e."Cusip", 6)) = need."IssuerNumber"
                UNION
                SELECT numbered."IssuerNumber", upper(numbered."Cusip") FROM numbered
            ), said AS MATERIALIZED (
                SELECT peer."IssuerNumber", peer."Cusip", named."Lei", named."Reporter"
                FROM peer
                CROSS JOIN LATERAL (
                    SELECT array_agg(c.at ORDER BY c.at) AS "At"
                    FROM unnest(string_to_array(peer."Cusip", NULL)) WITH ORDINALITY AS c(ch, at)
                    WHERE c.ch <> lower(c.ch)
                ) AS letters
                CROSS JOIN LATERAL (
                    SELECT array_agg(spelled."Cusip") AS "Cusips"
                    FROM generate_series(
                        0, (1 << least(coalesce(cardinality(letters."At"), 0), 10)) - 1
                    ) AS mask
                    CROSS JOIN LATERAL (
                        SELECT string_agg(
                                   CASE WHEN (mask >> (array_position(letters."At", c.at) - 1)) & 1 = 1
                                        THEN lower(c.ch) ELSE c.ch END,
                                   '' ORDER BY c.at) AS "Cusip"
                        FROM unnest(string_to_array(peer."Cusip", NULL))
                             WITH ORDINALITY AS c(ch, at)
                    ) AS spelled
                ) AS cased
                CROSS JOIN LATERAL (
                    SELECT upper(h."Lei") AS "Lei",
                           coalesce(
                               nullif(ltrim(f."RegistrantCik", '0'), ''),
                               CASE WHEN coalesce(cardinality(filer."SecondaryCiks"), 0) = 0
                                    THEN coalesce(
                                        nullif(ltrim(filer."Cik", '0'), ''),
                                        f."EquityIssuerId"::text) END) AS "Reporter"
                    FROM "NportHolding" AS h
                    JOIN "NportFiling" AS f ON f."Id" = h."NportFilingId"
                    LEFT JOIN "EquityIssuer" AS filer ON filer."Id" = f."EquityIssuerId"
                    WHERE h."Cusip" = ANY (cased."Cusips")
                      AND length(h."Lei") = 20
                    GROUP BY 1, 2
                ) AS named
            ), lei AS MATERIALIZED (
                SELECT DISTINCT "Lei" FROM said
            ), lei_owner AS MATERIALIZED (
                SELECT upper(r."FundLei") AS "Lei", ltrim(r."RegistrantCik", '0') AS "Cik"
                FROM "NCenFundReport" AS r
                WHERE upper(r."FundLei") IN (SELECT "Lei" FROM lei)
                UNION
                SELECT upper(r."RegistrantLei"), ltrim(r."RegistrantCik", '0')
                FROM "NCenRegistrantReport" AS r
                WHERE upper(r."RegistrantLei") IN (SELECT "Lei" FROM lei)
                UNION
                SELECT upper(n."SeriesLei"),
                       coalesce(
                           nullif(ltrim(n."RegistrantCik", '0'), ''),
                           CASE WHEN coalesce(cardinality(i."SecondaryCiks"), 0) = 0
                                THEN nullif(ltrim(i."Cik", '0'), '') END)
                FROM "NportFiling" AS n
                LEFT JOIN "EquityIssuer" AS i ON i."Id" = n."EquityIssuerId"
                WHERE upper(n."SeriesLei") IN (SELECT "Lei" FROM lei)
            ), stated AS MATERIALIZED (
                SELECT said."Cusip", min(o."Cik") AS "Cik"
                FROM said
                LEFT JOIN lei_owner AS o ON o."Lei" = said."Lei"
                GROUP BY 1
                HAVING count(DISTINCT o."Cik") = 1 AND bool_and(o."Cik" IS NOT NULL)
            ), witness AS MATERIALIZED (
                SELECT said."IssuerNumber", min(o."Cik") AS "Cik"
                FROM said
                LEFT JOIN lei_owner AS o ON o."Lei" = said."Lei"
                GROUP BY 1
                HAVING count(DISTINCT o."Cik") = 1 AND bool_and(o."Cik" IS NOT NULL)
                   AND count(DISTINCT said."Reporter") >= 2
            )
            SELECT admitted."EvidenceId", admitted."FromIssuerId", admitted."ToIssuerId",
                   admitted."ListedTicker", admitted."Cusip"
            FROM (
                SELECT n."Id" AS "EvidenceId", n."EquityIssuerId" AS "FromIssuerId",
                       n."ToIssuerId", n."ListedTicker", n."Cusip",
                       count(*) OVER (PARTITION BY n."Id") AS "Destinations"
                FROM numbered AS n
                WHERE (n."Held"
                       OR EXISTS (
                              SELECT 1 FROM witness AS w
                              WHERE w."IssuerNumber" = n."IssuerNumber" AND w."Cik" = n."ToCik"))
                  AND (NOT EXISTS (SELECT 1 FROM said WHERE said."Cusip" = upper(n."Cusip"))
                       OR EXISTS (
                              SELECT 1 FROM stated
                              WHERE stated."Cusip" = upper(n."Cusip") AND stated."Cik" = n."ToCik"))
            ) AS admitted
            WHERE admitted."Destinations" = 1
            ORDER BY admitted."FromIssuerId", admitted."ListedTicker", admitted."Cusip"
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
        Dictionary<Guid, int> Merges,
        EndedFunds Ended
    );

    /// <summary>
    /// The ended series (<see cref="EndedFundSeries"/>) and, for each symbol one of them carried,
    /// the issuer whose fund it was: the owner of its fund-directory row, or the one issuer holding
    /// the CIK that filed its annual report, with the last day of that fund's life. A symbol a live
    /// series of that issuer still carries has no home there. Read once per pass, so a fund's
    /// re-read under the locks answers as the pass did.
    /// </summary>
    internal sealed record EndedFunds(
        string[] SeriesIds,
        string[] HomeTickers,
        Guid[] HomeIssuerIds,
        DateOnly[] HomeEnds
    );

    internal static async Task<EndedFunds> LoadEndedFunds(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var ended = await EndedFundSeries.Load(dbContext, cancellationToken);
        var homes = await EndedFundSeries.LoadHomes(dbContext, ended, cancellationToken);
        return new EndedFunds(
            [.. ended.Keys],
            [.. homes.Select(home => home.Ticker)],
            [.. homes.Select(home => home.IssuerId)],
            [.. homes.Select(home => EndedFundSeries.EndOf(home.LastReport))]
        );
    }

    /// <summary>Moves every admitted fund and reports what moved.</summary>
    public async Task<Result> Transfer(CancellationToken cancellationToken) =>
        await Move(await Read(cancellationToken), cancellationToken);

    internal async Task<Survey> Read(CancellationToken cancellationToken)
    {
        List<ListedCusipTransferCandidate> candidates;
        List<ListedCusipTransferCandidate> siblings;
        Dictionary<Guid, int> merges;
        EndedFunds ended;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            if (dbContext.Database.IsRelational())
                dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
            ended = await LoadEndedFunds(dbContext, cancellationToken);
            candidates = await BuildCandidateQuery(dbContext, null, ended)
                .ToListAsync(cancellationToken);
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
        return new Survey(candidates, siblings, strays, merges, ended);
    }

    internal async Task<Result> Move(Survey survey, CancellationToken cancellationToken)
    {
        var (candidates, siblings, strays, merges, ended) = survey;
        var siblingIds = siblings.ToLookup(
            claim => (claim.ToIssuerId, claim.ListedTicker),
            claim => claim.EvidenceId
        );
        var funds = 0;
        var claims = 0;
        var positions = 0;
        var occupied = 0;
        var failed = 0;
        // One symbol can hold two funds: the one listing it now and an ended one that listed it
        // before, each moving to its own issuer.
        foreach (
            var fund in candidates.GroupBy(candidate =>
                (candidate.ListedTicker, candidate.ToIssuerId)
            )
        )
        {
            var listedTicker = fund.Key.ListedTicker;
            cancellationToken.ThrowIfCancellationRequested();
            var issuerIds = fund.SelectMany(claim => new[] { claim.FromIssuerId, claim.ToIssuerId })
                .Distinct()
                .ToList();
            var stray = issuerIds.Sum(issuerId =>
                strays.GetValueOrDefault((issuerId, listedTicker))
            );
            if (stray > 0)
            {
                occupied += stray;
                LogHeldBack(listedTicker, stray);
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
                    [.. siblingIds[(fund.Key.ToIssuerId, listedTicker)]],
                    issuerIds.Sum(issuerId => merges.GetValueOrDefault(issuerId)),
                    ended,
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
                    listedTicker
                );
                continue;
            }
            if (moved == null)
                continue;
            if (moved.Value.Occupied > 0)
            {
                occupied += moved.Value.Occupied;
                LogHeldBack(listedTicker, moved.Value.Occupied);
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
        EndedFunds ended,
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
        // The planner prices the staged query by its unknown stage sizes and compiles it, which
        // costs ten times the read itself; the locks are held meanwhile.
        await dbContext.Database.ExecuteSqlRawAsync("SET LOCAL jit = off", cancellationToken);
        // The directory or the claims may have changed since the pass listed this fund.
        var current = (
            await BuildCandidateQuery(dbContext, listedTicker, ended).ToListAsync(cancellationToken)
        )
            .Where(claim => claim.ToIssuerId == toIssuerId)
            .ToList();
        if (
            current.Count != claims.Count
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
