using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class Stock13FQuarterSummaryRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<Stock13FQuarterSummary>(dbContext)
{
    private const int RetainedQuarters = 4;

    // The limit plus one row distinguishes a complete book from a cut-off probe.
    private const int MaxBookLines = 16_000;
    private const int PruneBatchSize = 64;
    private const int RetrySeconds = 120;
    private const int OversizeRetrySeconds = 1800;

    // ALTER TABLE rewrites the trigger's catalog tuple even when an enable follows a disable.
    // Use each visible tuple's full transaction ID and OID, extending xmin against snapshot xmax
    // so a re-enable after 32-bit transaction ID wrap cannot revive an earlier book. Require
    // ALWAYS so writes in sessions using the replica role cannot bypass the position journal.
    internal const string PositionTriggerGeneration = """
        (
            SELECT CASE WHEN count(*) = 4 AND bool_and(t.tgenabled = 'A') THEN
                string_agg(t.oid::text || ':' || (
                    x.xmax - (x.xmax - t.xmin::text::bigint + 4294967296) % 4294967296
                )::text, '/' ORDER BY t.tgname)
            END
            FROM pg_trigger t
            CROSS JOIN (SELECT pg_snapshot_xmax(pg_current_snapshot())::text::bigint AS xmax) x
            WHERE t.tgrelid = to_regclass('"InstitutionalHolding"') AND NOT t.tgisinternal
                AND t.tgname IN ('HolderListChange_InstitutionalHoldingInsert',
                    'HolderListChange_InstitutionalHoldingUpdate',
                    'HolderListChange_InstitutionalHoldingDelete',
                    'HolderListChange_InstitutionalHoldingTruncate')
        )
        """;

    // A parse error on a missing table would abort the request's read-only transaction and
    // prevent falling back. The new column is installed atomically with the other book metadata.
    private Task<bool> IsAvailable(CancellationToken cancellationToken) =>
        !DbContext.Database.IsNpgsql()
            ? Task.FromResult(false)
            : DbContext
                .Database.SqlQueryRaw<bool>(
                    """
                    SELECT to_regclass('"HolderListChange"') IS NOT NULL AND EXISTS (
                        SELECT 1 FROM pg_constraint WHERE conrelid = to_regclass('"Stock13FQuarterSummary"')
                            AND conname = 'CK_Stock13FQuarterSummary_BookFormat' AND contype = 'c'
                    ) AS "Value"
                    """
                )
                .SingleAsync(cancellationToken);

    /// <summary>
    /// Returns only usable books from the reader's snapshot. Empty arrays in a valid book
    /// establish that the issuer has no common-share positions for that quarter.
    /// </summary>
    public async Task<List<Stock13FQuarterSummary>> ReadCurrent(
        Guid issuerId,
        DateOnly[] dates,
        CancellationToken cancellationToken,
        DateOnly[] presented = null
    )
    {
        if (!await IsAvailable(cancellationToken))
            return [];

        return await DbContext
            .Set<Stock13FQuarterSummary>()
            .FromSqlRaw(
                """
                SELECT s."EquityIssuerId", s."ReportDate", s."PositionRevision", s."TruncateRevision",
                    s."TriggerGeneration", s."AttemptedAt", s."IsOversized",
                    s."Holders", s."ListedTickers", s."Shares",
                    CASE WHEN s."ReportDate" = ANY({2}) THEN s."Values" ELSE '{{}}' END AS "Values",
                    CASE WHEN s."ReportDate" = ANY({2}) THEN s."Unvalued" ELSE '{{}}' END AS "Unvalued",
                    CASE WHEN s."ReportDate" = ANY({2}) THEN s."FilingDates" ELSE '{{}}' END AS "FilingDates",
                    CASE WHEN s."ReportDate" = ANY({2}) THEN s."Accessions" ELSE '{{}}' END AS "Accessions"
                FROM "Stock13FQuarterSummary" s
                WHERE s."EquityIssuerId" = {0} AND s."ReportDate" = ANY({1}) AND NOT s."IsOversized"
                    AND s."TruncateRevision" = (
                        SELECT coalesce(sum("Weight"), 0) FROM "HolderListChange" WHERE "Key" = 'holdings'
                    )
                    AND s."PositionRevision" = (
                        SELECT coalesce(sum("Weight"), 0) FROM "HolderListChange"
                        WHERE "Key" = 'holdings:' || s."EquityIssuerId" || ':' || to_char(s."ReportDate", 'YYYY-MM-DD')
                    )
                    AND s."TriggerGeneration" =
                """ + PositionTriggerGeneration,
                issuerId,
                dates,
                presented ?? dates
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Refreshes the missing or longest-unserved books first, at most <paramref name="books"/> of
    /// them. The indexed probe stops one row past the per-book limit, so an oversized issuer cannot
    /// consume the batch or publish a partial result. One statement reads revisions and contents and
    /// serializes builders across replicas.
    /// </summary>
    public async Task<Stock13FQuarterSummaryBatch> RefreshBatch(
        int books,
        CancellationToken cancellationToken
    )
    {
        if (!await IsAvailable(cancellationToken))
            return new Stock13FQuarterSummaryBatch();

        // Materialize recent summaries (scalar columns only) and journal sums once per batch so
        // candidate selection hash-joins instead of probing per row; LIKE avoids ICU collation
        // range traps and the exact key join isolates listing-label keys.
        var results = await DbContext
            .Database.SqlQueryRaw<Stock13FQuarterSummaryBatch>(
                """
                WITH acquired AS MATERIALIZED (
                    SELECT pg_try_advisory_xact_lock(1734918431, 20261210) AS locked
                ), recent AS MATERIALIZED (
                    SELECT "ReportDate", to_char("ReportDate", 'YYYY-MM-DD') AS date_text
                    FROM "AumQuarterlySnapshot" WHERE "StockCount" > 0
                    ORDER BY "ReportDate" DESC LIMIT {0}
                ), epoch AS MATERIALIZED (
                    SELECT (SELECT coalesce(sum("Weight"), 0)::bigint FROM "HolderListChange"
                        WHERE "Key" = 'holdings') AS truncated,
                """
                    + PositionTriggerGeneration
                    + """
                         AS generation
                    ), summary_recent AS MATERIALIZED (
                        SELECT s."EquityIssuerId", s."ReportDate", s."PositionRevision", s."TruncateRevision",
                            s."TriggerGeneration", s."AttemptedAt", s."IsOversized"
                        FROM "Stock13FQuarterSummary" s
                        WHERE (SELECT locked FROM acquired) AND (SELECT generation IS NOT NULL FROM epoch)
                            AND s."ReportDate" = ANY (ARRAY(SELECT "ReportDate" FROM recent))
                    ), rev AS MATERIALIZED (
                        SELECT "Key", coalesce(sum("Weight"), 0)::bigint AS revision
                        FROM "HolderListChange"
                        WHERE (SELECT locked FROM acquired) AND (SELECT generation IS NOT NULL FROM epoch)
                            AND "Key" LIKE 'holdings:%'
                            AND right("Key", 10) = ANY (ARRAY(SELECT date_text FROM recent))
                        GROUP BY "Key"
                    ), candidate AS MATERIALIZED (
                        SELECT a."EquityIssuerId", a."ReportDate", epoch.truncated, epoch.generation,
                            coalesce(r.revision, 0)::bigint AS positions
                        FROM acquired
                        JOIN recent ON acquired.locked
                        JOIN "StockQuarterlyActivity" a ON a."ReportDate" = recent."ReportDate"
                        CROSS JOIN epoch
                        LEFT JOIN summary_recent s
                            ON s."EquityIssuerId" = a."EquityIssuerId" AND s."ReportDate" = a."ReportDate"
                        LEFT JOIN rev r
                            ON r."Key" = 'holdings:' || a."EquityIssuerId" || ':' || recent.date_text
                        WHERE epoch.generation IS NOT NULL
                            AND (s."PositionRevision", s."TruncateRevision", s."TriggerGeneration")
                                IS DISTINCT FROM (coalesce(r.revision, 0)::bigint, epoch.truncated, epoch.generation)
                            AND (s."AttemptedAt" IS NULL OR s."AttemptedAt" <= now() -
                                make_interval(secs => CASE WHEN s."IsOversized" THEN {6} ELSE {5} END))
                        ORDER BY s."AttemptedAt" NULLS FIRST, a."CurrentFilerCount" DESC,
                            a."ReportDate" DESC, a."EquityIssuerId"
                        LIMIT {1}
                    ), retired AS (
                        DELETE FROM "Stock13FQuarterSummary"
                        WHERE (SELECT locked FROM acquired) AND (SELECT count(*) FROM recent) = {0}
                            AND (SELECT generation IS NOT NULL FROM epoch)
                            AND ctid IN (SELECT ctid FROM "Stock13FQuarterSummary"
                                WHERE "ReportDate" < (SELECT min("ReportDate") FROM recent)
                                ORDER BY "ReportDate" LIMIT {7})
                        RETURNING 1
                    ), books AS MATERIALIZED (
                        SELECT c.*, p.*, p.line_count > {4} AS oversized
                        FROM candidate c
                        CROSS JOIN LATERAL (
                            SELECT array_agg(h."InstitutionalHolderId" ORDER BY h.ordinal) AS holders,
                                array_agg(h."ListedTicker" ORDER BY h.ordinal) AS tickers,
                                array_agg(h."Shares" ORDER BY h.ordinal) AS shares,
                                array_agg(h."Value" ORDER BY h.ordinal) AS values,
                                array_agg(h."ValuePending" OR h."ValueUnavailable" ORDER BY h.ordinal) AS unvalued,
                                array_agg(h."FilingDate" ORDER BY h.ordinal) AS dates,
                                array_agg(h."AccessionNumber" ORDER BY h.ordinal) AS accessions,
                                count(*) AS line_count
                            FROM (
                                SELECT row_number() OVER () AS ordinal,
                                    h."InstitutionalHolderId", h."ListedTicker", h."Shares", h."Value",
                                    h."ValuePending", h."ValueUnavailable", h."FilingDate", h."AccessionNumber"
                                FROM "InstitutionalHolding" h
                                WHERE h."EquityIssuerId" = c."EquityIssuerId" AND h."ReportDate" = c."ReportDate"
                                    AND h."FilingType" = {2} AND h."ShareType" = {3} AND h."OptionType" IS NULL
                                LIMIT {4} + 1
                            ) h
                        ) p
                    ), saved AS (
                        INSERT INTO "Stock13FQuarterSummary" ("EquityIssuerId", "ReportDate", "PositionRevision",
                            "TruncateRevision", "TriggerGeneration", "AttemptedAt", "IsOversized",
                            "Holders", "ListedTickers", "Shares", "Values", "Unvalued", "FilingDates", "Accessions")
                        SELECT "EquityIssuerId", "ReportDate", positions, truncated, generation, now(), oversized,
                            CASE WHEN oversized THEN '{{}}' ELSE coalesce(holders, '{{}}') END,
                            CASE WHEN oversized THEN '{{}}' ELSE coalesce(tickers, '{{}}') END,
                            CASE WHEN oversized THEN '{{}}' ELSE coalesce(shares, '{{}}') END,
                            CASE WHEN oversized THEN '{{}}' ELSE coalesce(books.values, '{{}}') END,
                            CASE WHEN oversized THEN '{{}}' ELSE coalesce(unvalued, '{{}}') END,
                            CASE WHEN oversized THEN '{{}}' ELSE coalesce(dates, '{{}}') END,
                            CASE WHEN oversized THEN '{{}}' ELSE coalesce(accessions, '{{}}') END
                        FROM books
                        ON CONFLICT ("EquityIssuerId", "ReportDate") DO UPDATE SET
                            "PositionRevision" = excluded."PositionRevision", "TruncateRevision" = excluded."TruncateRevision",
                            "TriggerGeneration" = excluded."TriggerGeneration", "AttemptedAt" = excluded."AttemptedAt",
                            "IsOversized" = excluded."IsOversized", "Holders" = excluded."Holders",
                            "ListedTickers" = excluded."ListedTickers", "Shares" = excluded."Shares",
                            "Values" = excluded."Values", "Unvalued" = excluded."Unvalued",
                            "FilingDates" = excluded."FilingDates", "Accessions" = excluded."Accessions"
                        WHERE "Stock13FQuarterSummary"."TruncateRevision" <= excluded."TruncateRevision"
                            AND "Stock13FQuarterSummary"."PositionRevision" <= excluded."PositionRevision"
                        RETURNING "IsOversized"
                    )
                    SELECT (SELECT generation IS NOT NULL FROM epoch) AS "Supported",
                        (SELECT count(*) FROM saved WHERE NOT "IsOversized")::int AS "Published",
                        (SELECT count(*) FROM saved WHERE "IsOversized")::int AS "Oversized",
                        (SELECT count(*) FROM retired)::int AS "Retired",
                        (SELECT count(*) FROM books)::int AS "BooksProbed",
                        (SELECT coalesce(sum(line_count), 0) FROM books)::int AS "PositionLines"
                    """,
                RetainedQuarters,
                books,
                (int)FilingType.Form13F,
                (int)ShareType.Shares,
                MaxBookLines,
                RetrySeconds,
                OversizeRetrySeconds,
                PruneBatchSize
            )
            .ToListAsync(cancellationToken);
        return results.Single();
    }
}
