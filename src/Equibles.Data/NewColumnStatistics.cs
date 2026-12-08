using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Equibles.Data;

/// <summary>
/// Gives the planner statistics for columns a migration has just added. Run it right after the
/// migrations, before any host that reads the new columns starts.
/// </summary>
/// <remarks>
/// PostgreSQL holds no statistics for a new column until its table is next analyzed, and autovacuum
/// analyzes a table only after a share of its rows change. Until then a filter on the column is
/// assumed to keep one row in two hundred: a read that began filtering a 3.4 million row table on a
/// new nullable column went from 0.35 s to 17 s this way, until the next analyze.
/// </remarks>
public static class NewColumnStatistics
{
    /// <summary>
    /// How long one analyze waits for its table when another session holds it (a vacuum, an index
    /// being built). The command timeout after migrations is sized for index rebuilds, far longer
    /// than a start may wait.
    /// </summary>
    public static readonly TimeSpan DefaultLockWait = TimeSpan.FromSeconds(10);

    // Each table with its columns no analyze has measured. Left out, because no analyze would give
    // them the statistics row this looks for and they would be analyzed again on every start: a
    // table analyzed empty, a table of another role (pg_stats hides its statistics and the analyze
    // is refused) or under forced row security, a column whose statistics are switched off, a
    // virtual generated column, and a column whose type brings its own analyzer from an extension
    // (a geometry column of empty values). A table an extension installed is the extension's to
    // keep. pg_stats, unlike pg_statistic, is readable by the role that owns the tables. The last
    // column says the whole table must be analyzed: one never analyzed, or one with an index on an
    // expression, whose statistics an analyze of named columns does not gather.
    private const string UnmeasuredColumnsByTable = """
        SELECT format('%I.%I', n.nspname, c.relname),
               string_agg(format('%I', a.attname), ', ' ORDER BY a.attnum),
               c.reltuples < 0 OR EXISTS (
                   SELECT 1
                   FROM pg_index AS i
                   WHERE i.indrelid = c.oid
                     AND i.indexprs IS NOT NULL
               )
        FROM pg_attribute AS a
        JOIN pg_class AS c ON c.oid = a.attrelid
        JOIN pg_namespace AS n ON n.oid = c.relnamespace
        WHERE c.relkind = 'r'
          AND n.nspname <> 'information_schema'
          AND n.nspname NOT LIKE 'pg\_%'
          AND c.reltuples <> 0
          AND NOT c.relforcerowsecurity
          AND pg_has_role(c.relowner, 'USAGE')
          AND NOT EXISTS (
              SELECT 1
              FROM pg_depend AS d
              WHERE d.classid = 'pg_class'::regclass
                AND d.objid = c.oid
                AND d.deptype = 'e'
          )
          AND a.attnum > 0
          AND NOT a.attisdropped
          AND a.attgenerated <> 'v'
          AND a.attstattarget IS DISTINCT FROM 0
          AND NOT EXISTS (
              SELECT 1
              FROM pg_type AS t
              JOIN pg_depend AS d
                ON d.classid = 'pg_proc'::regclass
               AND d.objid = t.typanalyze::oid
               AND d.deptype = 'e'
              WHERE t.oid = a.atttypid
          )
          AND NOT EXISTS (
              SELECT 1
              FROM pg_stats AS s
              WHERE s.schemaname = n.nspname
                AND s.tablename = c.relname
                AND s.attname = a.attname
          )
        GROUP BY n.nspname, c.relname, c.oid, c.reltuples
        ORDER BY 1
        """;

    /// <summary>
    /// Analyzes the unmeasured columns of every table that has one and returns the tables it
    /// analyzed. Never throws: statistics that stay missing slow reads, they do not break them, so
    /// a failure (a table held by another session included) is logged and the host starts; the
    /// table is found again at the next start.
    /// </summary>
    public static async Task<IReadOnlyList<string>> MeasureNewColumns(
        this DbContext dbContext,
        ILogger logger,
        TimeSpan? lockWait = null,
        CancellationToken cancellationToken = default
    )
    {
        var analyzed = new List<string>();
        var connection = dbContext.Database.GetDbConnection();
        var timeoutSeconds = dbContext.Database.GetCommandTimeout();
        // Zero would mean no limit to PostgreSQL, the wait this exists to bound.
        var lockWaitMilliseconds = Math.Max(
            1,
            (long)(lockWait ?? DefaultLockWait).TotalMilliseconds
        );
        var opened = connection.State != ConnectionState.Open;
        try
        {
            if (opened)
                await connection.OpenAsync(cancellationToken);

            var tables = await Find(connection, timeoutSeconds, cancellationToken);
            for (var index = 0; index < tables.Count; index++)
            {
                var (table, columns, whole) = tables[index];
                try
                {
                    // Names come from format('%I'), quoted by the server. The lock wait is local
                    // to this transaction, so the session's own setting returns with its end.
                    await using var transaction = await connection.BeginTransactionAsync(
                        cancellationToken
                    );
                    await using var analyze = connection.CreateCommand();
                    analyze.Transaction = transaction;
                    analyze.CommandText = string.Create(
                        CultureInfo.InvariantCulture,
                        $"SET LOCAL lock_timeout = {lockWaitMilliseconds}; ANALYZE {table}{(whole ? "" : $" ({columns})")}"
                    );
                    if (timeoutSeconds.HasValue)
                        analyze.CommandTimeout = timeoutSeconds.Value;
                    await analyze.ExecuteNonQueryAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    analyzed.Add(table);
                }
                catch (Exception ex) when (ex is DbException or InvalidOperationException)
                {
                    logger.LogWarning(
                        ex,
                        "Could not analyze {Table}, whose column(s) {Columns} have no planner statistics; reads that filter on them may be slow until the table is next analyzed.",
                        table,
                        columns
                    );
                    if (connection.State != ConnectionState.Open)
                    {
                        if (index + 1 < tables.Count)
                            logger.LogWarning(
                                "The connection closed; {Count} more table(s) keep a column without planner statistics until the next start: {Tables}.",
                                tables.Count - index - 1,
                                string.Join(", ", tables.Skip(index + 1).Select(t => t.Table))
                            );
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
            when (ex is DbException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Stopped giving new columns planner statistics after the migrations; a table left without them is found again at the next start."
            );
        }
        finally
        {
            if (opened && connection.State == ConnectionState.Open)
                await connection.CloseAsync();
        }

        if (analyzed.Count > 0)
            logger.LogInformation(
                "Analyzed {Count} table(s) that had a column without planner statistics: {Tables}.",
                analyzed.Count,
                string.Join(", ", analyzed)
            );
        return analyzed;
    }

    private static async Task<List<(string Table, string Columns, bool Whole)>> Find(
        DbConnection connection,
        int? timeoutSeconds,
        CancellationToken cancellationToken
    )
    {
        await using var find = connection.CreateCommand();
        find.CommandText = UnmeasuredColumnsByTable;
        if (timeoutSeconds.HasValue)
            find.CommandTimeout = timeoutSeconds.Value;

        var tables = new List<(string, string, bool)>();
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tables.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
        return tables;
    }
}
