using Microsoft.EntityFrameworkCore;
using static Equibles.Sec.Repositories.MovedSymbolFacts;

namespace Equibles.Sec.Repositories;

/// <summary>Reads the stored records <see cref="MovedSymbolRule"/> judges recorded numbers by.</summary>
/// <remarks>
/// The tables read whole are small (tens of thousands of rows). Prices are read last and by listing
/// and day, only for the numbers whose verdict can depend on them.
/// </remarks>
public static class MovedSymbolNumbers
{
    /// <summary>
    /// The facts for every recorded number, or for the given CUSIPs alone. The narrowed read holds
    /// every record the rule can ask of those numbers, so both give a number the same verdict.
    /// Both also answer <see cref="MovedSymbolRule.OwnerOf"/>.
    /// </summary>
    public static async Task<MovedSymbolFacts> Load(
        DbContext dbContext,
        IReadOnlyCollection<string> cusips,
        CancellationToken cancellationToken
    )
    {
        var wanted = cusips?.Select(cusip => cusip.Trim().ToUpperInvariant()).Distinct().ToArray();
        var numbers = await Numbers(dbContext, wanted).ToListAsync(cancellationToken);
        var stretches = await Stretches(dbContext, wanted).ToListAsync(cancellationToken);
        var symbols =
            wanted == null ? null : stretches.Select(span => span.Symbol).Distinct().ToArray();
        var listings = await Listings(dbContext, symbols).ToListAsync(cancellationToken);
        var directory = await Directory(dbContext, symbols).ToListAsync(cancellationToken);
        var reports = await Reports(dbContext, symbols).ToListAsync(cancellationToken);
        var leis = await PortfolioLeis(
                dbContext,
                [
                    .. directory
                        .Select(fund => fund.SeriesId)
                        .Concat(reports.Select(report => report.SeriesId))
                        .Where(seriesId => !string.IsNullOrEmpty(seriesId))
                        .Distinct(),
                ]
            )
            .ToListAsync(cancellationToken);
        var ciks = await IssuerCiks(
                dbContext,
                [
                    .. directory
                        .Select(fund => fund.RegistrantCik)
                        .Concat(reports.Select(report => report.RegistrantCik))
                        .Where(cik => cik != null)
                        .Distinct(),
                ]
            )
            .ToListAsync(cancellationToken);

        var facts = new MovedSymbolFacts(
            numbers,
            stretches,
            listings,
            directory,
            reports,
            leis,
            ciks
        );
        var traded = MovedSymbolRule.LastTradesNeeded(facts);
        var changes = MovedSymbolRule.ClosesNeeded(facts);
        facts.AddPrices(
            traded.Count == 0
                ? []
                : await LastTrades(dbContext, [.. traded]).ToListAsync(cancellationToken),
            changes.Count == 0
                ? []
                : await Closes(dbContext, changes).ToListAsync(cancellationToken)
        );
        return facts;
    }

    internal static IQueryable<RecordedNumber> Numbers(DbContext dbContext, string[] cusips) =>
        dbContext.Database.SqlQuery<RecordedNumber>(
            $"""
            SELECT held."Id", held."HeldAs", held."EquityIssuerId", issuer."Name" AS "IssuerName",
                   held."ListedTicker", held."Cusip"
            FROM (
                SELECT e."Id", {(int)HeldAs.ListedClaim} AS "HeldAs", e."EquityIssuerId",
                       e."ListedTicker"::text AS "ListedTicker", upper(e."Cusip") AS "Cusip"
                FROM "EquityListingCusipEvidence" AS e
                UNION ALL
                SELECT a."Id", {(int)
                HeldAs.RetiredNumber}, a."EquityIssuerId", NULL, upper(a."Cusip")
                FROM "EquityIssuerCusipAlias" AS a
                UNION ALL
                SELECT s."Id", {(int)HeldAs.Security}, s."EquityIssuerId", NULL, upper(s."Cusip")
                FROM "EquitySecurity" AS s
                WHERE s."Cusip" IS NOT NULL
            ) AS held
            JOIN "EquityIssuer" AS issuer ON issuer."Id" = held."EquityIssuerId"
            WHERE {cusips}::text[] IS NULL OR held."Cusip" = ANY ({cusips}::text[])
            """
        );

    // Narrowed, every stretch under each symbol a number of the same family ever settled under:
    // the numbers' own, their neighbours' and what tells a family member's symbol passed on.
    internal static IQueryable<Stretch> Stretches(DbContext dbContext, string[] cusips) =>
        dbContext.Database.SqlQuery<Stretch>(
            $"""
            SELECT span."Cusip", span."Symbol", span."FirstSettledOn" AS "First",
                   span."LastSettledOn" AS "Last"
            FROM "FailToDeliverCusipSpan" AS span
            WHERE {cusips}::text[] IS NULL
               OR span."Symbol" IN (
                   SELECT kin."Symbol" FROM "FailToDeliverCusipSpan" AS kin
                   WHERE left(kin."Cusip", 6) IN (
                       SELECT left(c.cusip, 6) FROM unnest({cusips}::text[]) AS c(cusip)))
            """
        );

    internal static IQueryable<Listing> Listings(DbContext dbContext, string[] symbols) =>
        dbContext.Database.SqlQuery<Listing>(
            $"""
            SELECT l."Id", s."EquityIssuerId", l."Ticker", l."Active", l."IsReferenceListed",
                   p."EquityListingId" IS NOT NULL AS "IsPresentation",
                   upper(s."Cusip") AS "SecurityCusip"
            FROM "EquityListing" AS l
            JOIN "EquitySecurity" AS s ON s."Id" = l."EquitySecurityId"
            LEFT JOIN "EquityIssuerPresentation" AS p
              ON l."Id" IN (p."EquityListingId", p."PreviousEquityListingId")
             AND (l."Id" = p."EquityListingId"
                  OR EXISTS (SELECT 1 FROM "EquityListing" AS shown
                             WHERE shown."Id" = p."EquityListingId" AND shown."MarketCountryCode" <> 'US'))
             AND p."EquityIssuerId" = s."EquityIssuerId"
            WHERE l."MarketCountryCode" = 'US'
              AND ({symbols}::text[] IS NULL
                   OR regexp_replace(upper(l."Ticker"), '[^A-Z0-9]', '', 'g')
                      = ANY ({symbols}::text[]))
            """
        );

    internal static IQueryable<DirectoryFund> Directory(DbContext dbContext, string[] symbols) =>
        dbContext.Database.SqlQuery<DirectoryFund>(
            $"""
            SELECT f."SeriesId", f."EquityIssuerId", ltrim(f."RegistrantCik", '0') AS "RegistrantCik",
                   class.ticker AS "Ticker"
            FROM "FundSeries" AS f
            CROSS JOIN LATERAL unnest(f."ClassTickers") AS class(ticker)
            WHERE {symbols}::text[] IS NULL
               OR regexp_replace(upper(class.ticker), '[^A-Z0-9]', '', 'g')
                  = ANY ({symbols}::text[])
            """
        );

    internal static IQueryable<AnnualReport> Reports(DbContext dbContext, string[] symbols) =>
        dbContext.Database.SqlQuery<AnnualReport>(
            $"""
            SELECT DISTINCT x."Ticker", r."SeriesId", ltrim(r."RegistrantCik", '0') AS "RegistrantCik",
                   CASE WHEN length(r."FundLei") = 20 THEN upper(r."FundLei") END AS "Lei",
                   r."ReportEndingPeriod" AS "Period"
            FROM "NCenFundExchangeListing" AS x
            JOIN "NCenFundReport" AS r ON r."Id" = x."FundReportId"
            WHERE NOT r."IsSuperseded" AND x."Ticker" <> ''
              AND ({symbols}::text[] IS NULL
                   OR regexp_replace(upper(x."Ticker"), '[^A-Z0-9]', '', 'g')
                      = ANY ({symbols}::text[]))
            """
        );

    internal static IQueryable<PortfolioLei> PortfolioLeis(
        DbContext dbContext,
        string[] seriesIds
    ) =>
        dbContext.Database.SqlQuery<PortfolioLei>(
            $"""
            SELECT f."SeriesId", upper(newest."SeriesLei") AS "Lei"
            FROM "FundSeries" AS f
            JOIN "NportFiling" AS newest ON newest."Id" = f."LatestNportFilingId"
            WHERE f."SeriesId" = ANY ({seriesIds}::text[]) AND length(newest."SeriesLei") = 20
            """
        );

    internal static IQueryable<IssuerCik> IssuerCiks(DbContext dbContext, string[] ciks) =>
        dbContext.Database.SqlQuery<IssuerCik>(
            $"""
            SELECT DISTINCT stated."Cik", stated."EquityIssuerId"
            FROM (
                SELECT ltrim(i."Cik", '0') AS "Cik", i."Id" AS "EquityIssuerId"
                FROM "EquityIssuer" AS i
                UNION ALL
                SELECT ltrim(former.cik, '0'), i."Id"
                FROM "EquityIssuer" AS i
                CROSS JOIN LATERAL unnest(i."SecondaryCiks") AS former(cik)
            ) AS stated
            WHERE stated."Cik" <> '' AND stated."Cik" = ANY ({ciks}::text[])
              AND EXISTS (
                  SELECT 1 FROM "EquitySecurity" AS s
                  JOIN "EquityListing" AS l ON l."EquitySecurityId" = s."Id"
                  WHERE s."EquityIssuerId" = stated."EquityIssuerId"
                    AND l."MarketCountryCode" = 'US')
            """
        );

    internal static IQueryable<LastTrade> LastTrades(DbContext dbContext, Guid[] listingIds) =>
        dbContext.Database.SqlQuery<LastTrade>(
            $"""
            SELECT asked.id AS "EquityListingId", newest."Date"
            FROM unnest({listingIds}::uuid[]) AS asked(id)
            CROSS JOIN LATERAL (
                SELECT p."Date" FROM "EquityDailyStockPrice" AS p
                WHERE p."EquityListingId" = asked.id
                ORDER BY p."Date" DESC LIMIT 1
            ) AS newest
            """
        );

    internal static IQueryable<ChangeClose> Closes(
        DbContext dbContext,
        IReadOnlyCollection<(
            Guid EquityListingId,
            string Cusip,
            DateOnly From,
            DateOnly To
        )> changes
    )
    {
        var listingIds = changes.Select(change => change.EquityListingId).ToArray();
        var cusips = changes.Select(change => change.Cusip).ToArray();
        var from = changes.Select(change => change.From).ToArray();
        var to = changes.Select(change => change.To).ToArray();
        return dbContext.Database.SqlQuery<ChangeClose>(
            $"""
            SELECT asked.id AS "EquityListingId", asked.cusip AS "Cusip", stored."Date", stored."Close"
            FROM unnest({listingIds}::uuid[], {cusips}::text[], {from}::date[], {to}::date[])
                 AS asked(id, cusip, since, until)
            CROSS JOIN LATERAL (
                SELECT p."Date", p."Close" FROM "EquityDailyStockPrice" AS p
                WHERE p."EquityListingId" = asked.id
                  AND p."Date" BETWEEN asked.since AND asked.until
                OFFSET 0
            ) AS stored
            """
        );
    }
}
