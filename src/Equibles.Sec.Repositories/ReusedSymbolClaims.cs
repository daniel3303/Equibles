using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

/// <summary>
/// The one definition of a listed-CUSIP claim that belongs to an earlier user of a symbol: the
/// fails archive goes back years before a fund listed under the symbol, so a claim read from it by
/// today's symbol can carry the CUSIP of a company that used the symbol first.
/// </summary>
/// <remarks>
/// A claim is named only when every stored fact agrees. The issuer's own US listing of the symbol
/// is a reference listing whose whole price history is stored, and first traded more than
/// <see cref="GraceDays"/> days after the claim's CUSIP last settled under the symbol. The issuer
/// holds another CUSIP for the symbol that first settled as late, which is the listing's own. The
/// issuer never stated the symbol on an SEC cover page by then. And it holds nothing else with the
/// claim's issuer number, other claims that also ended before their own listing traded aside, since
/// an issuer number it shares means an earlier security of its own. A listing with no stored price,
/// or a claim with no settlement dates, proves nothing.
/// <para>
/// A pair on offer needs less, because refusing it removes nothing: a new fund's own number is
/// published weeks after the fund lists, so <see cref="QueryOffered"/> does not wait for one.
/// While the price history is incomplete, the first trading day is on or before the first stored
/// price, so a pair that settled near or after that price is no earlier user's. Any other pair of
/// such a listing cannot be told, and is named too.
/// </para>
/// </remarks>
public static class ReusedSymbolClaims
{
    /// <summary>
    /// How long a CUSIP can go without a settled fail, and a new listing without a stored price,
    /// before the two are taken for different securities.
    /// </summary>
    public const int GraceDays = 30;

    /// <summary>Every stored claim the rule names, narrowed to one issuer when given.</summary>
    public static IQueryable<ReusedSymbolClaim> Query(
        DbContext dbContext,
        Guid? equityIssuerId = null
    ) =>
        Query(dbContext, equityIssuerId is { } id ? [id] : null, [])
            .Where(claim => claim.HasLaterOwnNumber);

    /// <summary>
    /// The offered pairs a fund's issuer must not be given now, each dated from the archive's own
    /// spans: an earlier user's, whether or not the fund's own number is known yet, and one that
    /// cannot be told because <see cref="ReusedSymbolClaim.HasPriceHistory"/> is false. The caller
    /// offers only pairs it is about to store, since each also counts as evidence for the others.
    /// </summary>
    public static IQueryable<ReusedSymbolClaim> QueryOffered(
        DbContext dbContext,
        IReadOnlyCollection<(Guid EquityIssuerId, string ListedTicker, string Cusip)> offered
    ) =>
        Query(dbContext, [.. offered.Select(pair => pair.EquityIssuerId).Distinct()], offered)
            .Where(claim => claim.EvidenceId == null && claim.IsInvestmentCompany);

    private static IQueryable<ReusedSymbolClaim> Query(
        DbContext dbContext,
        Guid[] issuerIds,
        IReadOnlyCollection<(Guid EquityIssuerId, string ListedTicker, string Cusip)> offered
    )
    {
        var offeredIssuers = offered.Select(pair => pair.EquityIssuerId).ToArray();
        var offeredTickers = offered.Select(pair => pair.ListedTicker).ToArray();
        var offeredCusips = offered.Select(pair => pair.Cusip.Trim().ToUpperInvariant()).ToArray();
        return dbContext.Database.SqlQuery<ReusedSymbolClaim>(
            $"""
            WITH held AS MATERIALIZED (
                SELECT e."Id" AS "EvidenceId", e."EquityIssuerId", e."ListedTicker",
                       upper(e."Cusip") AS "Cusip", e."FirstSettledOn", e."LastSettledOn"
                FROM "EquityListingCusipEvidence" AS e
                WHERE {issuerIds}::uuid[] IS NULL OR e."EquityIssuerId" = ANY ({issuerIds}::uuid[])
                UNION ALL
                SELECT NULL::uuid, pair.issuer, pair.ticker, pair.cusip,
                       span."FirstSettledOn", span."LastSettledOn"
                FROM unnest({offeredIssuers}::uuid[], {offeredTickers}::text[],
                            {offeredCusips}::text[]) AS pair(issuer, ticker, cusip)
                LEFT JOIN "FailToDeliverCusipSpan" AS span
                  ON span."Cusip" = pair.cusip
                 AND span."Symbol" = regexp_replace(upper(pair.ticker), '[^A-Z0-9]', '', 'g')
            ), dated AS MATERIALIZED (
                SELECT held.*, listing."FirstTradedOn",
                       listing."Backfilled" AND listing."FirstTradedOn" IS NOT NULL
                           AS "HasPriceHistory",
                       coalesce(listing."Backfilled"
                                AND held."FirstSettledOn" <= held."LastSettledOn"
                                AND held."LastSettledOn" + {GraceDays} < listing."FirstTradedOn",
                                false) AS "Early"
                FROM held
                CROSS JOIN LATERAL (
                    SELECT bool_or(l."IsReferenceListed") AS "Reference",
                           bool_and(l."PriceHistoryBackfilled") AS "Backfilled",
                           min((SELECT p."Date" FROM "EquityDailyStockPrice" AS p
                                WHERE p."EquityListingId" = l."Id"
                                ORDER BY p."Date" LIMIT 1)) AS "FirstTradedOn"
                    FROM "EquityListing" AS l
                    JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
                    WHERE s."EquityIssuerId" = held."EquityIssuerId"
                      AND l."Ticker" = held."ListedTicker" AND l."MarketCountryCode" = 'US'
                ) AS listing
                WHERE listing."Reference"
            )
            SELECT claim."EvidenceId", claim."EquityIssuerId", issuer."Name" AS "IssuerName",
                   claim."ListedTicker", claim."Cusip", claim."LastSettledOn",
                   claim."FirstTradedOn", claim."HasPriceHistory",
                   coalesce(lower(issuer."EntityType") = 'investment', false) AS "IsInvestmentCompany",
                   EXISTS (
                       SELECT 1 FROM dated AS own
                       WHERE own."EquityIssuerId" = claim."EquityIssuerId"
                         AND own."ListedTicker" = claim."ListedTicker"
                         AND own."Cusip" <> claim."Cusip"
                         AND own."FirstSettledOn" <= own."LastSettledOn"
                         AND own."FirstSettledOn" > claim."LastSettledOn" + {GraceDays}
                   ) AS "HasLaterOwnNumber"
            FROM dated AS claim
            JOIN "EquityIssuer" AS issuer ON issuer."Id" = claim."EquityIssuerId"
            WHERE (claim."EvidenceId" IS NULL AND NOT claim."HasPriceHistory"
                   AND coalesce(claim."LastSettledOn" + {GraceDays} < claim."FirstTradedOn", true))
               OR (claim."Early"
                AND NOT EXISTS (
                    SELECT 1 FROM "EquityIssuerTickerEvidence" AS stated
                    WHERE stated."EquityIssuerId" = claim."EquityIssuerId"
                      AND regexp_replace(upper(stated."Ticker"), '[^A-Z0-9]', '', 'g')
                          = regexp_replace(upper(claim."ListedTicker"), '[^A-Z0-9]', '', 'g')
                      AND stated."FiledDate" <= claim."LastSettledOn" + {GraceDays})
                AND NOT EXISTS (
                    SELECT 1 FROM "EquitySecurity" AS s
                    WHERE s."EquityIssuerId" = claim."EquityIssuerId"
                      AND upper(left(s."Cusip", 6)) = left(claim."Cusip", 6))
                AND NOT EXISTS (
                    SELECT 1 FROM "EquityIssuerCusipAlias" AS a
                    WHERE a."EquityIssuerId" = claim."EquityIssuerId"
                      AND upper(left(a."Cusip", 6)) = left(claim."Cusip", 6))
                AND NOT EXISTS (
                    SELECT 1 FROM held AS other
                    WHERE other."EquityIssuerId" = claim."EquityIssuerId"
                      AND left(other."Cusip", 6) = left(claim."Cusip", 6)
                      AND NOT EXISTS (
                          SELECT 1 FROM dated AS early
                          WHERE early."Early" AND early."Cusip" = other."Cusip")))
            """
        );
    }
}
