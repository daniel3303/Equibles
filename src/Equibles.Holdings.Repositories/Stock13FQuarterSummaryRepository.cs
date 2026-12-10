using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class Stock13FQuarterSummaryRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<Stock13FQuarterSummary>(dbContext)
{
    private const int RetainedQuarters = 4;
    private const int BatchSize = 64;

    // Check the writers of these two revisions specifically. Other holder-list triggers and the
    // producer heartbeat protect derived list inputs, which this as-filed projection does not use.
    private const string PositionTriggersEnabled = """
        (
            SELECT count(*) = 4 FROM pg_trigger
            WHERE tgrelid = '"InstitutionalHolding"'::regclass
                AND NOT tgisinternal AND tgenabled IN ('O', 'A')
                AND tgname IN ('HolderListChange_InstitutionalHoldingInsert',
                    'HolderListChange_InstitutionalHoldingUpdate',
                    'HolderListChange_InstitutionalHoldingDelete',
                    'HolderListChange_InstitutionalHoldingTruncate')
        )
        """;

    /// <summary>
    /// Returns only books whose revisions match the statement's snapshot. A missing row is
    /// unknown, while a present row with empty arrays is a verified empty book.
    /// </summary>
    public Task<List<Stock13FQuarterSummary>> ReadCurrent(
        Guid issuerId,
        DateOnly[] dates,
        CancellationToken cancellationToken,
        DateOnly[] presented = null
    ) =>
        !DbContext.Database.IsNpgsql()
            ? Task.FromResult(new List<Stock13FQuarterSummary>())
            : DbContext
                .Set<Stock13FQuarterSummary>()
                .FromSqlRaw(
                    """
                    SELECT s."EquityIssuerId", s."ReportDate", s."PositionRevision", s."TruncateRevision",
                        s."Holders", s."ListedTickers", s."Shares",
                        CASE WHEN s."ReportDate" = ANY({2}) THEN s."Values" ELSE '{{}}' END AS "Values",
                        CASE WHEN s."ReportDate" = ANY({2}) THEN s."Unvalued" ELSE '{{}}' END AS "Unvalued",
                        CASE WHEN s."ReportDate" = ANY({2}) THEN s."FilingDates" ELSE '{{}}' END AS "FilingDates",
                        CASE WHEN s."ReportDate" = ANY({2}) THEN s."Accessions" ELSE '{{}}' END AS "Accessions"
                    FROM "Stock13FQuarterSummary" s
                    WHERE s."EquityIssuerId" = {0} AND s."ReportDate" = ANY({1})
                        AND s."TruncateRevision" = (
                            SELECT coalesce(sum("Weight"), 0) FROM "HolderListChange" WHERE "Key" = 'holdings'
                        )
                        AND s."PositionRevision" = (
                            SELECT coalesce(sum("Weight"), 0) FROM "HolderListChange"
                            WHERE "Key" = 'holdings:' || s."EquityIssuerId" || ':' || to_char(s."ReportDate", 'YYYY-MM-DD')
                        )
                        AND
                    """ + PositionTriggersEnabled,
                    issuerId,
                    dates,
                    presented ?? dates
                )
                .AsNoTracking()
                .ToListAsync(cancellationToken);

    /// <summary>
    /// Refreshes the busiest changed books from the recent published stock-activity quarters.
    /// Each batch commits independently and the revision doubles as its resume marker. The
    /// payload and both revisions are read by one statement, so a concurrent import either
    /// supplies both or invalidates the batch's result. The advisory lock caps the fleet at one
    /// builder and does not block a request or an importer.
    /// </summary>
    public Task<int> RefreshBatch(CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            WITH acquired AS MATERIALIZED (
                SELECT pg_try_advisory_xact_lock(1734918431, 20261210) AS locked
            ), recent AS MATERIALIZED (
                SELECT "ReportDate" FROM "AumQuarterlySnapshot" WHERE "StockCount" > 0
                ORDER BY "ReportDate" DESC LIMIT {0}
            ), epoch AS MATERIALIZED (
                SELECT coalesce(sum("Weight"), 0)::bigint AS revision FROM "HolderListChange" WHERE "Key" = 'holdings'
            ), candidate AS MATERIALIZED (
                SELECT a."EquityIssuerId", a."ReportDate", epoch.revision AS truncated, r.revision AS positions
                FROM acquired
                JOIN recent ON acquired.locked
                JOIN "StockQuarterlyActivity" a USING ("ReportDate")
                CROSS JOIN epoch
                CROSS JOIN LATERAL (
                    SELECT coalesce(sum("Weight"), 0)::bigint AS revision FROM "HolderListChange"
                    WHERE "Key" = 'holdings:' || a."EquityIssuerId" || ':' || to_char(a."ReportDate", 'YYYY-MM-DD')
                ) r
                LEFT JOIN "Stock13FQuarterSummary" s USING ("EquityIssuerId", "ReportDate")
                WHERE (s."PositionRevision", s."TruncateRevision") IS DISTINCT FROM (r.revision, epoch.revision)
                    AND
            """
                + PositionTriggersEnabled
                + """
                    ORDER BY a."CurrentFilerCount" DESC, a."ReportDate" DESC, a."EquityIssuerId"
                    LIMIT {1}
                ), retired AS (
                    DELETE FROM "Stock13FQuarterSummary"
                    WHERE (SELECT locked FROM acquired) AND (SELECT count(*) FROM recent) = {0}
                        AND "ReportDate" < (SELECT min("ReportDate") FROM recent)
                )
                INSERT INTO "Stock13FQuarterSummary" ("EquityIssuerId", "ReportDate", "PositionRevision",
                    "TruncateRevision", "Holders", "ListedTickers", "Shares", "Values", "Unvalued",
                    "FilingDates", "Accessions")
                SELECT c."EquityIssuerId", c."ReportDate", c.positions, c.truncated,
                    coalesce(p.holders, '{{}}'), coalesce(p.tickers, '{{}}'), coalesce(p.shares, '{{}}'),
                    coalesce(p.values, '{{}}'), coalesce(p.unvalued, '{{}}'), coalesce(p.dates, '{{}}'),
                    coalesce(p.accessions, '{{}}')
                FROM candidate c
                CROSS JOIN LATERAL (
                    SELECT array_agg(h."InstitutionalHolderId" ORDER BY h."Id") AS holders,
                        array_agg(h."ListedTicker" ORDER BY h."Id") AS tickers,
                        array_agg(h."Shares" ORDER BY h."Id") AS shares,
                        array_agg(h."Value" ORDER BY h."Id") AS values,
                        array_agg(h."ValuePending" OR h."ValueUnavailable" ORDER BY h."Id") AS unvalued,
                        array_agg(h."FilingDate" ORDER BY h."Id") AS dates,
                        array_agg(h."AccessionNumber" ORDER BY h."Id") AS accessions
                    FROM "InstitutionalHolding" h
                    WHERE h."EquityIssuerId" = c."EquityIssuerId" AND h."ReportDate" = c."ReportDate"
                        AND h."FilingType" = {2} AND h."ShareType" = {3} AND h."OptionType" IS NULL
                ) p
                ON CONFLICT ("EquityIssuerId", "ReportDate") DO UPDATE SET
                    "PositionRevision" = excluded."PositionRevision", "TruncateRevision" = excluded."TruncateRevision",
                    "Holders" = excluded."Holders", "ListedTickers" = excluded."ListedTickers",
                    "Shares" = excluded."Shares", "Values" = excluded."Values", "Unvalued" = excluded."Unvalued",
                    "FilingDates" = excluded."FilingDates", "Accessions" = excluded."Accessions"
                WHERE "Stock13FQuarterSummary"."TruncateRevision" <= excluded."TruncateRevision"
                    AND "Stock13FQuarterSummary"."PositionRevision" <= excluded."PositionRevision"
                """,
            [RetainedQuarters, BatchSize, (int)FilingType.Form13F, (int)ShareType.Shares],
            cancellationToken
        );
}
