using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Finra.HostedService.Contracts;
using Equibles.Finra.HostedService.Models;
using Equibles.Finra.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Finds the rows a company's listing carries from the closed company that used its ticker before it.
/// The imports map today's symbols onto every historical file, so the new holder is filed the closed
/// one's history. The numbers of the fails archive say which rows are proven to be the closed
/// company's (<see cref="CompanySymbolStartRule"/>). With
/// <see cref="WorkerOptions.ReconcileReusedCompanySymbols"/> off, each refresh only stores what it would
/// do. <see cref="ReusedFundSymbolService"/> does the same for a fund's listing, by its first price.
/// </summary>
[Service]
public class ReusedCompanySymbolService
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly EquityIssuerRepository _issuers;
    private readonly BackfillStateRepository _backfillStates;
    private readonly FinraImportPartitionRepository _partitions;
    private readonly FinraListingCoverageRepository _coverage;
    private readonly DestinationStartsReader _destinations;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ReusedCompanySymbolService> _logger;
    private readonly bool _acts;
    private readonly IReadOnlyList<IEarlySymbolRows> _datasets;

    public ReusedCompanySymbolService(
        EquiblesFinancialDbContext dbContext,
        EquityIssuerRepository issuers,
        BackfillStateRepository backfillStates,
        FinraImportPartitionRepository partitions,
        FinraListingCoverageRepository coverage,
        ShortInterestSettlementRepository settlements,
        ListingSymbolStartDeriver symbolStarts,
        TimeProvider timeProvider,
        IOptions<WorkerOptions> workerOptions,
        ILogger<ReusedCompanySymbolService> logger
    )
    {
        _dbContext = dbContext;
        _issuers = issuers;
        _backfillStates = backfillStates;
        _partitions = partitions;
        _coverage = coverage;
        _destinations = new DestinationStartsReader(dbContext, symbolStarts);
        _timeProvider = timeProvider;
        _logger = logger;
        _acts = workerOptions.Value.ReconcileReusedCompanySymbols;
        _datasets = SymbolRowDatasets.Create(dbContext, settlements);
    }

    /// <summary>
    /// Runs <see cref="Refresh"/> unless a check of this day was started already, by this worker or
    /// another. A failed one is not repeated before the next day.
    /// </summary>
    /// <returns>The number of listings read, or null when nothing ran.</returns>
    public async Task<int?> CheckDaily(CancellationToken cancellationToken)
    {
        var startedAt = _timeProvider.GetUtcNow().UtcDateTime;
        var day = DateOnly.FromDateTime(startedAt);
        var claimed = await _dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "CompanySymbolCheck" ("CheckedOn", "StartedAt", "Listings")
            VALUES ({day}, {startedAt}, 0) ON CONFLICT ("CheckedOn") DO NOTHING
            """,
            cancellationToken
        );
        if (claimed == 0)
            return null;
        var listings = await Refresh(cancellationToken);
        var finishedAt = _timeProvider.GetUtcNow().UtcDateTime;
        await _dbContext
            .Set<CompanySymbolCheck>()
            .Where(check => check.CheckedOn == day)
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(check => check.Listings, listings)
                        .SetProperty(check => check.FinishedAt, finishedAt),
                cancellationToken
            );
        _logger.LogInformation(
            "Reused company symbols ({Mode}): read {Listings} listings in {Seconds:F1} s",
            _acts ? "acting" : "preview only",
            listings,
            (finishedAt - startedAt).TotalSeconds
        );
        return listings;
    }

    /// <summary>
    /// Derives every start again and stores, per listing, what becomes of the rows in question. With
    /// the setting on it also moves the proven short-volume, short-interest and weekly rows, and asks
    /// the fails import to read the archive again for the rest.
    /// </summary>
    /// <returns>The number of listings whose symbol a closed company used before.</returns>
    public async Task<int> Refresh(CancellationToken cancellationToken)
    {
        // A symbol's numbers may be missing or cut short until then, and every start rests on them.
        if (!await FailsArchive.IsSettlementSweepComplete(_dbContext, cancellationToken))
            return 0;

        var symbols = await RefreshStarts(cancellationToken);
        var placed = (await Place(symbols, write: false, cancellationToken)).ToLookup(rows =>
            rows.ListingId
        );
        await Store(symbols, placed, cancellationToken);
        if (!_acts)
            return symbols.Count;
        foreach (
            var symbol in symbols.Where(symbol =>
                placed[symbol.Listing.EquityListingId].Any(rows => rows.Leaves && IsMovedHere(rows))
            )
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Act(symbol, cancellationToken);
        }
        return symbols.Count;
    }

    /// <summary>
    /// The given listings whose proven rows may still move to a closed one, so no other rule may
    /// withdraw them first. An unresolved symbol is none: its rows never move, and waiting for it would
    /// never end. None while the setting is off.
    /// </summary>
    public async Task<IReadOnlySet<(Guid EquityListingId, string Ticker)>> LoadWaiting(
        IReadOnlyCollection<(Guid EquityListingId, string Ticker)> listings,
        CancellationToken cancellationToken
    )
    {
        if (!_acts || listings.Count == 0)
            return new HashSet<(Guid, string)>();
        var asked = listings.ToHashSet();
        var symbols = (
            await ReusedCompanySymbols.Load(_dbContext, onlyListingId: null, cancellationToken)
        )
            .Where(symbol => asked.Contains(Key(symbol)))
            .ToList();
        if (!await FailsArchive.IsSettlementSweepComplete(_dbContext, cancellationToken))
            return symbols.Select(Key).ToHashSet();

        var acting = (
            await _dbContext
                .Set<EquityListingCompanySymbolStart>()
                .AsNoTracking()
                .Where(start => start.ConfirmedAt != null && start.OwedBefore == start.StartsOn)
                .ToListAsync(cancellationToken)
        ).ToDictionary(start => (start.EquityListingId, start.Ticker), start => start.StartsOn);
        var started = symbols.Where(symbol => symbol.StartsOn != null).ToList();
        var settled = started
            .Where(symbol => acting.GetValueOrDefault(Key(symbol)) == symbol.StartsOn)
            .ToList();
        var unmoved = (await Place(settled, write: false, cancellationToken))
            .Where(rows =>
                IsMovedHere(rows)
                && (rows.Leaves || rows.Outcome == CompanySymbolRowOutcome.ClosedListingUndecided)
            )
            .Select(rows => rows.ListingId)
            .ToHashSet();
        return started
            .Except(settled)
            .Concat(settled.Where(symbol => unmoved.Contains(symbol.Listing.EquityListingId)))
            .Select(Key)
            .ToHashSet();
    }

    private static (Guid EquityListingId, string Ticker) Key(ReusedCompanySymbol symbol) =>
        (symbol.Listing.EquityListingId, symbol.Listing.ListedTicker);

    // The archive names the number of each fail, so the fails import moves those row by row instead.
    private static bool IsMovedHere(CompanySymbolDataset dataset) =>
        dataset != CompanySymbolDataset.FailsToDeliver;

    private static bool IsMovedHere(PlacedSymbolRows rows) => IsMovedHere(rows.Dataset);

    // With the setting on, under the CUSIP identity lock besides the directory's: the fails import records
    // what it keeps from a listing under the same lock, so nothing is recorded on a start this refresh
    // lifts meanwhile.
    private async Task<List<ReusedCompanySymbol>> RefreshStarts(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await using var transaction = await _issuers.BeginDirectoryIdentityHold(cancellationToken);
        if (_acts)
            await _issuers.BeginCusipIdentityWrite(cancellationToken);
        var symbols = await ReusedCompanySymbols.Load(
            _dbContext,
            onlyListingId: null,
            cancellationToken
        );
        var found = symbols.ToDictionary(Key);
        var failsFloors = new Dictionary<string, DateTime>();
        var stored = await _dbContext
            .Set<EquityListingCompanySymbolStart>()
            .ToListAsync(cancellationToken);
        var gone = new List<EquityListingCompanySymbolStart>();
        foreach (var start in stored)
        {
            if (!found.Remove((start.EquityListingId, start.Ticker), out var symbol))
            {
                gone.Add(start);
                continue;
            }
            Update(start, symbol, now);
            if (_acts)
                await SettleOwedDates(start, symbol, now, failsFloors, cancellationToken);
            else if (start.FailsReadCusips.Count > 0)
                // The fails import files every row under the listing meanwhile, so the archive has to be
                // read again once the setting is back on.
                start.FailsReadCusips = [];
        }
        await Release(gone, now, failsFloors, cancellationToken);
        foreach (var symbol in found.Values)
        {
            var start = new EquityListingCompanySymbolStart
            {
                EquityListingId = symbol.Listing.EquityListingId,
                Ticker = symbol.Listing.ListedTicker,
            };
            Update(start, symbol, now);
            // A start waits for a second refresh, and Update confirms one it finds unchanged.
            start.ConfirmedAt = null;
            _dbContext.Add(start);
        }
        await _dbContext.SaveChangesAsync(cancellationToken);
        await _backfillStates.LowerFloors(failsFloors, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _dbContext.ChangeTracker.Clear();
        return symbols;
    }

    private static void Update(
        EquityListingCompanySymbolStart start,
        ReusedCompanySymbol symbol,
        DateTime now
    )
    {
        var provenCusips = ProvenCusips(symbol);
        if (
            start.StartsOn != symbol.StartsOn
            || start.ClosedEquityListingId != symbol.ClosedListingId
        )
        {
            start.ConfirmedAt = null;
            start.RecordedAt = now;
        }
        else if (symbol.StartsOn != null)
        {
            start.ConfirmedAt ??= now;
        }
        if (
            start.Unresolved != symbol.Unresolved
            || start.FirstOwnDay != symbol.FirstOwnDay
            || start.QuestionedBefore != symbol.QuestionedBefore
            || !start.ProvenCusips.SequenceEqual(provenCusips)
        )
            start.RecordedAt = now;
        start.StartsOn = symbol.StartsOn;
        start.Unresolved = symbol.Unresolved;
        start.ClosedEquityListingId = symbol.ClosedListingId;
        start.FirstOwnDay = symbol.FirstOwnDay;
        start.QuestionedBefore = symbol.QuestionedBefore;
        // A new list counts as a change even when it holds the same numbers.
        if (!start.ProvenCusips.SequenceEqual(provenCusips))
            start.ProvenCusips = provenCusips;
    }

    private static List<string> ProvenCusips(ReusedCompanySymbol symbol) =>
        [.. symbol.Proven.Select(number => number.Cusip).Distinct().Order(StringComparer.Ordinal)];

    // Dates that are the listing's own again sit under complete import markers, so each is reopened as
    // soon as no start covers it, confirmed or not. Rows already moved stay where they are.
    private async Task SettleOwedDates(
        EquityListingCompanySymbolStart start,
        ReusedCompanySymbol symbol,
        DateTime now,
        Dictionary<string, DateTime> failsFloors,
        CancellationToken cancellationToken
    )
    {
        if (
            start.OwedBefore is { } owedBefore
            && (start.StartsOn == null || start.StartsOn < owedBefore)
        )
        {
            await Reopen(start, owedBefore, now, failsFloors, cancellationToken);
            start.OwedBefore = start.StartsOn;
            if (start.StartsOn == null)
            {
                start.WithdrawnFrom = null;
                start.FailsSkippedFrom = null;
                start.FailsReadCusips = [];
            }
        }
        if (start.StartsOn is not { } startsOn || start.ConfirmedAt == null)
            return;

        // The archive is read again from the first fail of a number not read for yet, and from where the
        // imports stopped refusing before a later start took over.
        var readFrom = symbol
            .Proven.Where(number => !start.FailsReadCusips.Contains(number.Cusip))
            .Min(number => (DateOnly?)number.FirstSettledOn);
        if (start.OwedBefore < startsOn && !(readFrom < start.OwedBefore))
            readFrom = start.OwedBefore;
        if (readFrom is { } first)
            LowerFailsFloor(failsFloors, start.Ticker, first);
        if (!start.FailsReadCusips.SequenceEqual(start.ProvenCusips))
            start.FailsReadCusips = [.. start.ProvenCusips];
        start.OwedBefore = startsOn;
    }

    // The starts of listings whose symbol is no longer a reused one. While the setting is off nothing may
    // be reopened, so one that owes dates stays until it can pay. One on a listing that retired waits
    // unchanged: the imports map active listings only, so they could not file its dates again.
    private async Task Release(
        IReadOnlyCollection<EquityListingCompanySymbolStart> starts,
        DateTime now,
        Dictionary<string, DateTime> failsFloors,
        CancellationToken cancellationToken
    )
    {
        if (starts.Count == 0)
            return;
        var listingIds = starts.Select(start => start.EquityListingId).ToList();
        var listed = (
            await _dbContext
                .Set<EquityListing>()
                .Where(listing =>
                    listingIds.Contains(listing.Id) && listing.Active && listing.DelistedOn == null
                )
                .Select(listing => listing.Id)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        foreach (var start in starts)
        {
            await _dbContext
                .Set<EquityListingCompanySymbolRows>()
                .Where(rows =>
                    rows.EquityListingId == start.EquityListingId && rows.Ticker == start.Ticker
                )
                .ExecuteDeleteAsync(cancellationToken);
            if (start.OwedBefore is not { } owedBefore)
            {
                _dbContext.Remove(start);
                continue;
            }
            if (!listed.Contains(start.EquityListingId))
                continue;
            start.StartsOn = null;
            if (_acts)
            {
                await Reopen(start, owedBefore, now, failsFloors, cancellationToken);
                _dbContext.Remove(start);
                continue;
            }
            if (start.Unresolved != CompanySymbolUnresolvedReason.NoLongerReused)
                start.RecordedAt = now;
            start.Unresolved = CompanySymbolUnresolvedReason.NoLongerReused;
            start.ConfirmedAt = null;
        }
    }

    // From the start's new value, or from the first date it kept from the listing when it is gone.
    private async Task Reopen(
        EquityListingCompanySymbolStart start,
        DateOnly before,
        DateTime now,
        Dictionary<string, DateTime> failsFloors,
        CancellationToken cancellationToken
    )
    {
        // The limit a fund's start has too: dates the imports refused before the first one whose rows left
        // the listing stay unread when the start goes. They never had a row, and no record names them.
        var from =
            start.StartsOn
            ?? start.WithdrawnFrom
            ?? ShortVolumeImportService.FirstConsolidatedFileDate;
        var through = before.AddDays(-1);
        await SymbolStartPartitions.Owe(
            _coverage,
            start.EquityListingId,
            start.Ticker,
            from,
            through,
            now,
            cancellationToken
        );
        var reopened = await SymbolStartPartitions.ReopenFiltered(
            _partitions,
            from,
            through,
            cancellationToken
        );
        if ((start.StartsOn ?? start.FailsSkippedFrom) is { } failsFrom)
            LowerFailsFloor(failsFloors, start.Ticker, failsFrom);
        _logger.LogInformation(
            "The start of {Ticker} on listing {ListingId} moved earlier or lifted; marked {From}..{Through} owed, reopened {Count} filtered partitions and the fails archive from {FailsFrom}",
            start.Ticker,
            start.EquityListingId,
            from,
            through,
            reopened,
            start.StartsOn ?? start.FailsSkippedFrom
        );
    }

    private static void LowerFailsFloor(
        Dictionary<string, DateTime> floors,
        string ticker,
        DateOnly from
    )
    {
        var name = FailsArchive.SkippedTickerPrefix + ticker;
        var floor = FailsArchive.FrontierOf(FailsArchive.GetFileNames(from)[0]);
        if (!floors.TryGetValue(name, out var earlier) || floor < earlier)
            floors[name] = floor;
    }

    // One listing at a time, in a transaction that keeps the directory still, its numbers with the CUSIP
    // identity lock, and the writers that hold only the issuer rows, in the order every writer of several
    // takes them. Everything is then read again, and a listing whose start or closed companies changed
    // meanwhile waits for the next day.
    private async Task Act(ReusedCompanySymbol expected, CancellationToken cancellationToken)
    {
        await using var transaction = await _issuers.BeginDirectoryIdentityHold(cancellationToken);
        await _issuers.BeginCusipIdentityWrite(cancellationToken);
        var locked = IssuersOf(expected);
        await _issuers.LockIssuersForNoKeyUpdate(locked, cancellationToken);
        var symbol = (
            await ReusedCompanySymbols.Load(
                _dbContext,
                expected.Listing.EquityListingId,
                cancellationToken
            )
        ).SingleOrDefault(found => Key(found) == Key(expected));
        var start = await _dbContext
            .Set<EquityListingCompanySymbolStart>()
            .SingleOrDefaultAsync(
                row =>
                    row.EquityListingId == expected.Listing.EquityListingId
                    && row.Ticker == expected.Listing.ListedTicker,
                cancellationToken
            );
        // A row taken before its date is recorded as owed could not be returned.
        if (
            symbol?.StartsOn == null
            || IssuersOf(symbol).Except(locked).Any()
            || start?.ConfirmedAt == null
            || start.StartsOn != symbol.StartsOn
            || start.OwedBefore != symbol.StartsOn
        )
            return;

        var placed = await Place([symbol], write: true, cancellationToken);
        Count(start, placed.Where(rows => rows.Leaves && IsMovedHere(rows)).ToList());
        await _dbContext.SaveChangesAsync(cancellationToken);
        await Store(
            [symbol],
            placed
                .Where(rows => !rows.Leaves || !IsMovedHere(rows))
                .ToLookup(rows => rows.ListingId),
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);
        _dbContext.ChangeTracker.Clear();
    }

    private static List<Guid> IssuersOf(ReusedCompanySymbol symbol) =>
        [
            symbol.Listing.EquityIssuerId,
            .. symbol.Proven.Select(number => number.Closed.EquityIssuerId).Distinct(),
        ];

    private static void Count(
        EquityListingCompanySymbolStart start,
        IReadOnlyCollection<PlacedSymbolRows> taken
    )
    {
        if (taken.Count == 0)
            return;
        int Rows(CompanySymbolRowOutcome outcome) =>
            taken.Where(rows => rows.Outcome == outcome).Sum(rows => rows.Count);
        var first = taken.Min(rows => rows.FirstOn);
        if (!(start.WithdrawnFrom <= first))
            start.WithdrawnFrom = first;
        start.MovedRows += Rows(CompanySymbolRowOutcome.Moves);
        start.IdenticalDuplicates += Rows(CompanySymbolRowOutcome.IdenticalDuplicate);
        start.ConflictingDuplicates += Rows(CompanySymbolRowOutcome.ConflictingDuplicate);
    }

    // Each dataset reads the rows of every listing at once.
    private async Task<List<PlacedSymbolRows>> Place(
        IReadOnlyCollection<ReusedCompanySymbol> symbols,
        bool write,
        CancellationToken cancellationToken
    )
    {
        if (symbols.Count == 0)
            return [];
        var closed =
            new Dictionary<
                Guid,
                (string Ticker, IReadOnlyCollection<FailToDeliverCusipSpan> Spans)
            >();
        foreach (var symbol in symbols.Where(symbol => symbol.StartsOn != null))
        {
            List<FailToDeliverCusipSpan> spans =
            [
                .. symbol.Numbers.Select(number => new FailToDeliverCusipSpan
                {
                    Cusip = number.Cusip,
                    FirstSettledOn = number.FirstSettledOn,
                    LastSettledOn = number.LastSettledOn,
                }),
            ];
            foreach (var number in symbol.Proven)
                closed[number.Closed.ListingId] = (symbol.Listing.ListedTicker, spans);
        }
        var starts = await _destinations.LoadClosed(closed, cancellationToken);
        // The fails import goes by each row's own number, whatever the closed listing's starts say.
        var admitting = starts.Keys.ToDictionary(
            listingId => listingId,
            _ => new DestinationStarts()
        );
        var placed = new List<PlacedSymbolRows>();
        foreach (var dataset in _datasets)
        {
            var moves = IsMovedHere(dataset.Dataset);
            placed.AddRange(
                await dataset.Place(
                    [
                        .. symbols.Select(symbol => new CompanySymbolRowPlan(
                            symbol,
                            symbol.StartsOn == null ? NoDestinations
                                : moves ? starts
                                : admitting
                        )),
                    ],
                    write && moves,
                    cancellationToken
                )
            );
        }
        return placed;
    }

    private static readonly Dictionary<Guid, DestinationStarts> NoDestinations = [];

    // Writes only what differs, so a listing nothing changed for is not written again.
    private async Task Store(
        IReadOnlyCollection<ReusedCompanySymbol> symbols,
        ILookup<Guid, PlacedSymbolRows> placed,
        CancellationToken cancellationToken
    )
    {
        var listingIds = symbols.Select(symbol => symbol.Listing.EquityListingId).ToList();
        // A listing merged away since its start was stored took its preview along.
        await using var transaction = await _issuers.BeginDirectoryIdentityHold(cancellationToken);
        var held = (
            await _dbContext
                .Set<EquityListingCompanySymbolStart>()
                .Where(start => listingIds.Contains(start.EquityListingId))
                .Select(start => new { start.EquityListingId, start.Ticker })
                .ToListAsync(cancellationToken)
        )
            .Select(start => (start.EquityListingId, start.Ticker))
            .ToHashSet();
        var stored = (
            await _dbContext
                .Set<EquityListingCompanySymbolRows>()
                .Where(rows => listingIds.Contains(rows.EquityListingId))
                .ToListAsync(cancellationToken)
        ).ToLookup(rows => (rows.EquityListingId, rows.Ticker));
        foreach (var key in symbols.Select(Key).Where(held.Contains))
        {
            var kept = new HashSet<Guid>();
            foreach (var found in placed[key.EquityListingId])
            {
                var rows = stored[key]
                    .FirstOrDefault(each =>
                        each.Dataset == found.Dataset
                        && each.Outcome == found.Outcome
                        && each.ClosedEquityListingId == found.ClosedListingId
                    );
                if (rows == null)
                {
                    rows = new EquityListingCompanySymbolRows
                    {
                        EquityListingId = key.EquityListingId,
                        Ticker = key.Ticker,
                        Dataset = found.Dataset,
                        Outcome = found.Outcome,
                        ClosedEquityListingId = found.ClosedListingId,
                    };
                    _dbContext.Add(rows);
                }
                rows.FirstOn = found.FirstOn;
                rows.LastOn = found.LastOn;
                rows.RowCount = found.Count;
                kept.Add(rows.Id);
            }
            _dbContext.RemoveRange(stored[key].Where(rows => !kept.Contains(rows.Id)));
        }
        await _dbContext.SaveChangesAsync(cancellationToken);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        _dbContext.ChangeTracker.Clear();
    }
}
