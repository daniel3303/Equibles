using System.Data;
using System.Data.Common;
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
    // A table that holds rows, with a column no analyze has measured. A table never analyzed
    // (reltuples below zero) or analyzed empty is left to autovacuum, a column whose statistics
    // are switched off is never measured, and a virtual generated column stores none: each would
    // otherwise be analyzed again on every start. A table an extension installed (a geocoder's
    // lookup tables, say) is the extension's to keep. pg_stats, unlike pg_statistic, is readable
    // by the role that owns the tables.
    private const string TablesWithUnmeasuredColumns = """
        SELECT DISTINCT format('%I.%I', n.nspname, c.relname)
        FROM pg_attribute AS a
        JOIN pg_class AS c ON c.oid = a.attrelid
        JOIN pg_namespace AS n ON n.oid = c.relnamespace
        WHERE c.relkind = 'r'
          AND n.nspname <> 'information_schema'
          AND n.nspname NOT LIKE 'pg\_%'
          AND c.reltuples > 0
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
              FROM pg_stats AS s
              WHERE s.schemaname = n.nspname
                AND s.tablename = c.relname
                AND s.attname = a.attname
          )
        ORDER BY 1
        """;

    /// <summary>
    /// Analyzes every table that has a column without statistics and returns the tables it
    /// analyzed. Never throws: statistics that stay missing slow reads, they do not break them, so
    /// a failure is logged and the host starts.
    /// </summary>
    public static async Task<IReadOnlyList<string>> MeasureNewColumns(
        this DbContext dbContext,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        var analyzed = new List<string>();
        var connection = dbContext.Database.GetDbConnection();
        var timeoutSeconds = dbContext.Database.GetCommandTimeout();
        var opened = connection.State != ConnectionState.Open;
        try
        {
            if (opened)
                await connection.OpenAsync(cancellationToken);

            foreach (var table in await FindTables(connection, timeoutSeconds, cancellationToken))
            {
                try
                {
                    await using var analyze = connection.CreateCommand();
                    // The name comes from format('%I.%I'), quoted by the server.
                    analyze.CommandText = $"ANALYZE {table}";
                    if (timeoutSeconds.HasValue)
                        analyze.CommandTimeout = timeoutSeconds.Value;
                    await analyze.ExecuteNonQueryAsync(cancellationToken);
                    analyzed.Add(table);
                }
                catch (DbException ex)
                {
                    logger.LogWarning(
                        ex,
                        "Could not analyze {Table}, which has a column without planner statistics; reads that filter on it may be slow until the table is next analyzed.",
                        table
                    );
                }
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            logger.LogWarning(
                ex,
                "Could not look for columns without planner statistics after the migrations."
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

    private static async Task<List<string>> FindTables(
        DbConnection connection,
        int? timeoutSeconds,
        CancellationToken cancellationToken
    )
    {
        await using var find = connection.CreateCommand();
        find.CommandText = TablesWithUnmeasuredColumns;
        if (timeoutSeconds.HasValue)
            find.CommandTimeout = timeoutSeconds.Value;

        var tables = new List<string>();
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tables.Add(reader.GetString(0));
        return tables;
    }
}
