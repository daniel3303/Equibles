using System.Data.Common;
using Equibles.Data;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Equibles.EquityMarkets.Repositories;

public class FirdsInstrumentRecordRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<FirdsInstrumentRecord>(dbContext)
{
    public IQueryable<FirdsInstrumentRecord> GetLive(DateTime asOf) =>
        GetAll()
            .Where(row =>
                row.RemovedAt == null && (row.TerminationDate == null || row.TerminationDate > asOf)
            );

    // "authority|venue|relevant venue|class" for every other equity class a market names as its companies' own listed
    // equity (EquityMarket.OtherEquityClasses): a line of the market's own register, on one of its FIRDS venues, that
    // FIRDS homes on the market. No other market can then count the line or home it. A market may name a class another
    // market names too: the venue and its relevant venue still belong to one market.
    private static readonly List<string> OtherEquityLines =
    [
        .. EquityMarketCatalog
            .All.Where(market => market.FirdsAuthority != null)
            .SelectMany(market =>
                from equityClass in market.OtherEquityClasses
                from venue in market.FirdsVenueCodes
                from home in market.HomeVenueCodes
                select $"{market.FirdsAuthority}|{venue}|{home}|{equityClass}"
            ),
    ];

    // Ordinary and preference shares, and a class a market names as its own listed equity where FIRDS homes the line on
    // that market and no register lists a share of the line's issuer under another ISIN; any other receipt,
    // convertible, unit or structured product is not a stock. A line that names no issuer cannot show it is the
    // issuer's only one, and a share row of the line's own ISIN (registers can class one ISIN differently) is no
    // second line.
    public IQueryable<FirdsInstrumentRecord> GetLiveShares(DateTime asOf)
    {
        var live = GetLive(asOf);
        // A local, so the list travels as one array parameter; read from the field it is written into every query that
        // composes this filter, once per use, and planning each of them reads it again.
        var otherEquityLines = OtherEquityLines;
        return live.Where(row =>
            row.Cfi.StartsWith("ES")
            || row.Cfi.StartsWith("EP")
            || otherEquityLines.Contains(
                row.Authority
                    + "|"
                    + row.Mic
                    + "|"
                    + row.RelevantTradingVenue
                    + "|"
                    + row.Cfi.Substring(0, 2)
            )
                && row.Lei != null
                && !live.Any(share =>
                    share.Lei == row.Lei
                    && share.Isin != row.Isin
                    && (share.Cfi.StartsWith("ES") || share.Cfi.StartsWith("EP"))
                )
        );
    }

    // The universe check a directory row must pass: a live share line the market's authority records on one of
    // its venues, the line filed on the relevant venue itself first when there is one.
    public Task<FirdsInstrumentRecord> GetLiveShare(
        string isin,
        string authority,
        IReadOnlyList<string> venueCodes,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) =>
        GetLiveShares(asOf)
            .Where(row =>
                row.Authority == authority && row.Isin == isin && venueCodes.Contains(row.Mic)
            )
            .OrderBy(row => row.Mic == row.RelevantTradingVenue ? 0 : 1)
            .ThenBy(row => row.Mic)
            .FirstOrDefaultAsync(cancellationToken);

    // The product check a directory row must pass: a live exchange-traded fund (CFI CE) or commodity/note (CFI EY) line
    // the market's authority records on one of its venues. A live debt line (CFI D) answers only when asked for, after any
    // product line, for a row its exchange lists as a commodity or note.
    public Task<FirdsInstrumentRecord> GetLiveProduct(
        string isin,
        string authority,
        IReadOnlyList<string> venueCodes,
        DateTime asOf,
        bool orDebt = false,
        CancellationToken cancellationToken = default
    ) =>
        GetLive(asOf)
            .Where(row =>
                (
                    row.Cfi.StartsWith("CE")
                    || row.Cfi.StartsWith("EY")
                    || orDebt && row.Cfi.StartsWith("D")
                )
                && row.Authority == authority
                && row.Isin == isin
                && venueCodes.Contains(row.Mic)
            )
            .OrderBy(row => row.Cfi.StartsWith("D") ? 1 : 0)
            .ThenBy(row => row.Mic)
            .FirstOrDefaultAsync(cancellationToken);

    // The ISINs the register holds on the market's venues without one live line there: terminated, or gone from its
    // newest full set. An ISIN it never recorded is not among them.
    public async Task<HashSet<string>> GetEndedIsins(
        IReadOnlyCollection<string> isins,
        string authority,
        IReadOnlyList<string> venueCodes,
        DateTime asOf,
        CancellationToken cancellationToken = default
    )
    {
        var live = GetLive(asOf)
            .Where(row => row.Authority == authority && venueCodes.Contains(row.Mic));
        return (
            await GetAll()
                .Where(row =>
                    row.Authority == authority
                    && isins.Contains(row.Isin)
                    && venueCodes.Contains(row.Mic)
                    && !live.Any(line => line.Isin == row.Isin)
                )
                .Select(row => row.Isin)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet(StringComparer.Ordinal);
    }

    // Every live share line FIRDS holds for one ISIN, across registers, for home decisions that weigh its other venues.
    public Task<List<FirdsInstrumentRecord>> GetLiveShareLines(
        string isin,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) => GetLiveShares(asOf).Where(row => row.Isin == isin).ToListAsync(cancellationToken);

    // The line each of the ISINs' own relevant venue files in one register. That row states the issuer the venue
    // admitted; a row another venue files names whoever reported it, at times the reporting firm itself.
    public Task<List<FirdsInstrumentRecord>> GetRelevantVenueLines(
        string authority,
        IReadOnlyCollection<string> isins,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) =>
        GetLive(asOf)
            .Where(row =>
                row.Authority == authority
                && isins.Contains(row.Isin)
                && row.Mic == row.RelevantTradingVenue
            )
            .ToListAsync(cancellationToken);

    // The depositary receipts any register names the issuer for.
    public Task<List<string>> GetReceiptIsins(
        string lei,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) =>
        GetLive(asOf)
            .Where(row => row.Lei == lei && row.Cfi.StartsWith("ED"))
            .Select(row => row.Isin)
            .Distinct()
            .ToListAsync(cancellationToken);

    // Live shares homed on the market: by relevant venue, or by the issuer's own request where FIRDS names a relevant
    // venue the issuer never sought (EquityMarketDirectoryGate.IsHomedByIssuerRequest, by the same conditions). It
    // never counts a requested line of a share homed nowhere (EquityMarketDirectoryGate.IsUnhomedRequestedLine), so a
    // market's stored share listings may exceed it by those lines.
    public Task<int> CountHomeShares(
        EquityMarket market,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) => GetHomeShareIsins(market, asOf).CountAsync(cancellationToken);

    public IQueryable<string> GetHomeShareIsins(EquityMarket market, DateTime asOf)
    {
        var homeVenues = market.HomeVenueCodes;
        var firdsVenues = market.FirdsVenueCodes;
        var outsideFirds = EquityMarketCatalog.IssuingCountriesHomedOutsideFirds;
        var live = GetLiveShares(asOf).Where(row => row.Authority == market.FirdsAuthority);
        var requested = live.Where(row =>
            firdsVenues.Contains(row.Mic)
            && !outsideFirds.Contains(row.Isin.Substring(0, 2))
            && !homeVenues.Contains(row.RelevantTradingVenue)
            && live.Any(line =>
                line.Isin == row.Isin
                && firdsVenues.Contains(line.Mic)
                && line.IssuerRequested == true
            )
            && live.Any(line => line.Isin == row.Isin && line.Mic == row.RelevantTradingVenue)
            && !live.Any(line =>
                line.Isin == row.Isin
                && line.Mic == row.RelevantTradingVenue
                && line.IssuerRequested != false
            )
            && !live.Any(line =>
                line.Isin == row.Isin
                && line.IssuerRequested != false
                && !firdsVenues.Contains(line.Mic)
                && !homeVenues.Contains(line.Mic)
            )
        );
        // Correlated by ISIN, so only the few candidates probe the ISIN index instead of hashing every home set.
        foreach (
            var homedThere in EquityMarketCatalog
                .All.Where(other =>
                    other.Code != market.Code && !other.AwaitsPrices && other.FirdsAuthority != null
                )
                .Select(other => HomeLinesByRelevantVenue(other, asOf))
        )
            requested = requested.Where(row => !homedThere.Any(line => line.Isin == row.Isin));
        return HomeLinesByRelevantVenue(market, asOf)
            .Select(row => row.Isin)
            .Union(requested.Select(row => row.Isin));
    }

    // Live shares whose relevant venue is a home venue. Where the market requires it, the issuer must also have sought
    // (or not denied) a home admission, since venues elsewhere misreport the flag on their own listings.
    private IQueryable<FirdsInstrumentRecord> HomeLinesByRelevantVenue(
        EquityMarket market,
        DateTime asOf
    )
    {
        var authority = market.FirdsAuthority;
        var homeVenues = market.HomeVenueCodes;
        var live = GetLiveShares(asOf).Where(row => row.Authority == authority);
        var home = live.Where(row => homeVenues.Contains(row.RelevantTradingVenue));
        if (market.HomeRequiresIssuerRequest)
            home = home.Where(row =>
                live.Any(line =>
                    line.Isin == row.Isin
                    && homeVenues.Contains(line.Mic)
                    && line.IssuerRequested != false
                )
            );
        return home;
    }

    // The venues holding a row of one product group (CFI CE funds, EY commodities and notes), live or retired.
    public async Task<HashSet<string>> GetProductVenues(
        string authority,
        string cfiGroup,
        CancellationToken cancellationToken = default
    ) =>
        (
            await GetAll()
                .Where(row => row.Authority == authority && row.Cfi.StartsWith(cfiGroup))
                .Select(row => row.Mic)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet(StringComparer.Ordinal);

    private static readonly string KeyColumns = Columns(FirdsInstrumentColumns.Key);
    private static readonly string AllColumns = Columns(FirdsInstrumentColumns.All);

    // The key refuses a batch that states one line twice, whose last statement no join could tell.
    private static readonly string CreateStage = $"""
        CREATE TEMP TABLE firds_stage (LIKE "FirdsInstrumentRecord", PRIMARY KEY ({KeyColumns}))
        ON COMMIT DROP
        """;

    private static readonly string FillStage = $"""
        INSERT INTO firds_stage ({AllColumns})
        SELECT * FROM unnest({string.Join(
            ", ",
            FirdsInstrumentColumns.All.Select(column => column.ParameterName)
        )})
        """;

    // Two statements, since ON CONFLICT DO UPDATE locks every conflicting row even where its WHERE is false, and that
    // lock dirties the page the skipped update was meant to leave alone.
    private static readonly string InsertNew = $"""
        INSERT INTO "FirdsInstrumentRecord" ({AllColumns})
        SELECT {AllColumns} FROM firds_stage
        ON CONFLICT ({KeyColumns}) DO NOTHING
        """;

    // A line that ended without a date keeps the moment its end was first observed: each replay carries a later one, which
    // is no change. A live line, and one that states its own end date, carries none, which brings a removed row back.
    private const string RemovedAt = """
        CASE WHEN staged."RemovedAt" IS NOT NULL THEN coalesce(stored."RemovedAt", staged."RemovedAt") END
        """;

    private static readonly string UpdateChanged = $"""
        UPDATE "FirdsInstrumentRecord" AS stored
        SET ({Columns(FirdsInstrumentColumns.Payload)}, "RemovedAt", "ObservedAt")
            = ({Columns(
            FirdsInstrumentColumns.Payload,
            "staged."
        )}, {RemovedAt}, staged."ObservedAt")
        FROM firds_stage AS staged
        WHERE ({Columns(FirdsInstrumentColumns.Key, "stored.")})
                = ({Columns(FirdsInstrumentColumns.Key, "staged.")})
            AND ({Columns(FirdsInstrumentColumns.Payload, "stored.")}, stored."RemovedAt")
                IS DISTINCT FROM ({Columns(FirdsInstrumentColumns.Payload, "staged.")}, {RemovedAt})
        """;

    private static string Columns(IEnumerable<FirdsInstrumentColumn> columns, string of = "") =>
        string.Join(", ", columns.Select(column => of + column.Quoted));

    // pg_advisory_lock's first key, naming this lock family; the second is the authority's.
    private const int LockFamily = 1163282537;

    // The server process that granted the lock this context holds.
    private int? _lockingSession;

    // Holds the authority's register for this context until disposed, or answers null while another importer holds it. The
    // lock outlives the transactions on purpose: a retirement goes by the keys one importer read, so no other may store a
    // later statement between that read and the sweep. The connection stays open, and every write below runs on it.
    public async Task<IAsyncDisposable> TryHoldRegister(
        string authority,
        CancellationToken cancellationToken = default
    )
    {
        await DbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var granted = await DbContext
                .Database.SqlQuery<bool>(
                    $"SELECT pg_try_advisory_lock({LockFamily}, hashtext({authority})) AS \"Value\""
                )
                .SingleAsync(cancellationToken);
            if (granted)
            {
                _lockingSession = Session;
                return new RegisterHold(this, authority);
            }
        }
        catch
        {
            await Release(authority);
            throw;
        }
        await DbContext.Database.CloseConnectionAsync();
        return null;
    }

    private int Session => ((NpgsqlConnection)DbContext.Database.GetDbConnection()).ProcessID;

    // The pool resets a returned connection only when it is next used, so a lock left on it would outlast the import.
    private async Task Release(string authority)
    {
        _lockingSession = null;
        try
        {
            await DbContext.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_unlock({LockFamily}, hashtext({authority}))"
            );
        }
        catch (DbException)
        {
            // A session that no longer answers has ended, and its locks with it.
        }
        finally
        {
            await DbContext.Database.CloseConnectionAsync();
        }
    }

    private sealed class RegisterHold(FirdsInstrumentRecordRepository records, string authority)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await records.Release(authority);
    }

    // Stores what a register states of each line, one statement per line, and returns how many rows that wrote. A line
    // whose stored row already says the same is not written at all, so its ObservedAt keeps saying since when.
    public Task<int> UpsertRange(
        IEnumerable<FirdsInstrumentRecord> rows,
        CancellationToken cancellationToken = default
    )
    {
        var batch = rows.ToList();
        return InOneTransaction(
            async token =>
            {
                await DbContext.Database.ExecuteSqlRawAsync(CreateStage, token);
                await DbContext.Database.ExecuteSqlRawAsync(
                    FillStage,
                    FirdsInstrumentColumns.All.Select(column => column.Parameter(batch)),
                    token
                );
                var inserted = await DbContext.Database.ExecuteSqlRawAsync(InsertNew, token);
                return inserted + await DbContext.Database.ExecuteSqlRawAsync(UpdateChanged, token);
            },
            cancellationToken
        );
    }

    // After a complete full set of one CFI category: every live row of that category whose key the set never stated is
    // gone. Another category's rows come from its own full set, so they are never swept here. The keys are what the
    // caller read, never what a stamp on the rows says, and unless all of them reached the database nothing is retired.
    // An empty set retires the whole category: only the caller knows whether what it read may truly hold nothing.
    // ObservedAt stays: RemovedAt alone dates the end of a line the register simply stopped stating.
    public Task<int> RetireAbsent(
        string authority,
        char category,
        IReadOnlySet<(string Isin, string Mic)> stated,
        DateTime removedAt,
        CancellationToken cancellationToken = default
    ) =>
        InOneTransaction(
            async token =>
            {
                await DbContext.Database.ExecuteSqlRawAsync(
                    """
                    CREATE TEMP TABLE firds_stated ON COMMIT DROP AS
                    SELECT "Isin", "Mic" FROM "FirdsInstrumentRecord" WITH NO DATA
                    """,
                    token
                );
                await DbContext.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO firds_stated ("Isin", "Mic")
                    SELECT * FROM unnest(
                        {stated.Select(line => line.Isin).ToArray()}::text[],
                        {stated.Select(line => line.Mic).ToArray()}::text[])
                    """,
                    token
                );
                // No statistics exist for a temporary table until it is analyzed, and a full set is half a million keys.
                await DbContext.Database.ExecuteSqlRawAsync("ANALYZE firds_stated", token);
                var staged = await DbContext
                    .Database.SqlQueryRaw<int>(
                        "SELECT count(*)::integer AS \"Value\" FROM firds_stated"
                    )
                    .SingleAsync(token);
                if (staged != stated.Count)
                    throw new InvalidOperationException(
                        $"{staged} of the {stated.Count} lines {authority} states in category {category} were staged; no line is retired."
                    );
                return await DbContext.Database.ExecuteSqlAsync(
                    $"""
                    UPDATE "FirdsInstrumentRecord" AS stored
                    SET "RemovedAt" = {removedAt}
                    WHERE stored."Authority" = {authority}
                        AND starts_with(stored."Cfi", {category.ToString()})
                        AND stored."RemovedAt" IS NULL
                        AND NOT EXISTS (
                            SELECT 1 FROM firds_stated AS stated
                            WHERE stated."Isin" = stored."Isin" AND stated."Mic" = stored."Mic")
                    """,
                    token
                );
            },
            cancellationToken
        );

    // The context otherwise opens its connection per command, and a connection returned to the pool loses its temporary
    // tables: the connection is held from the first statement to the commit, which drops them.
    private Task<int> InOneTransaction(
        Func<CancellationToken, Task<int>> work,
        CancellationToken cancellationToken
    ) =>
        DbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async token =>
                {
                    await DbContext.Database.OpenConnectionAsync(token);
                    try
                    {
                        // A dropped connection reopens as another session, without the lock.
                        if (_lockingSession is { } locking && locking != Session)
                            throw new InvalidOperationException(
                                "The database session holding the register's lock ended; nothing more is written in this pass."
                            );
                        await using var transaction =
                            await DbContext.Database.BeginTransactionAsync(token);
                        var written = await work(token);
                        await transaction.CommitAsync(token);
                        return written;
                    }
                    finally
                    {
                        await DbContext.Database.CloseConnectionAsync();
                    }
                },
                cancellationToken
            );
}
