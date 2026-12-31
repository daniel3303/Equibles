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
    /// Derives every start again and stores, per listing, what becomes of the rows in question. With
    /// the setting on it also moves the proven short-volume, short-interest and weekly rows, and asks
    /// the fails import to read the archive again for the rest.
    /// </summary>
    /// <returns>The number of listings whose symbol a closed company used before.</returns>
    public async Task<int> Refresh(CancellationToken cancellationToken)
    {
        // A symbol's numbers may be missing or cut short until then, and every start rests on them.
        if (!await FailsArchive.IsSettlementSweepComplete(_dbContext, cancellationToken))
        {
            _logger.LogInformation(
                "Reused company symbols: waiting for the fails archive to be read through"
            );
            return await _dbContext
                .Set<EquityListingCompanySymbolStart>()
                .CountAsync(cancellationToken);
        }

        var symbols = await RefreshStarts(cancellationToken);
        var totals = new Dictionary<(CompanySymbolDataset, CompanySymbolRowOutcome), int>();
        foreach (var symbol in symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var rows in await Settle(symbol, cancellationToken))
                totals[(rows.Dataset, rows.Outcome)] =
                    totals.GetValueOrDefault((rows.Dataset, rows.Outcome)) + rows.Dates.Count;
        }
        _logger.LogInformation(
            "Reused company symbols ({Mode}): {Listings} listings, {Started} with a start; {Rows}",
            _acts ? "done" : "would do",
            symbols.Count,
            symbols.Count(symbol => symbol.StartsOn != null),
            string.Join(
                ", ",
                totals
                    .OrderBy(entry => entry.Key)
                    .Select(entry => $"{entry.Key.Item1} {entry.Key.Item2}: {entry.Value}")
            )
        );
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
        var waiting = new HashSet<(Guid, string)>();
        if (!_acts || listings.Count == 0)
            return waiting;
        var asked = listings.ToHashSet();
        var symbols = (
            await ReusedCompanySymbols.Load(_dbContext, onlyListingId: null, cancellationToken)
        )
            .Where(symbol => asked.Contains(Key(symbol)))
            .ToList();
        var archiveRead = await FailsArchive.IsSettlementSweepComplete(
            _dbContext,
            cancellationToken
        );
        foreach (var symbol in symbols)
        {
            if (!archiveRead)
            {
                waiting.Add(Key(symbol));
                continue;
            }
            if (symbol.StartsOn == null)
                continue;
            var acting = await _dbContext
                .Set<EquityListingCompanySymbolStart>()
                .AnyAsync(
                    start =>
                        start.EquityListingId == symbol.Listing.EquityListingId
                        && start.Ticker == symbol.Listing.ListedTicker
                        && start.ConfirmedAt != null
                        && start.OwedBefore == symbol.StartsOn,
                    cancellationToken
                );
            if (
                !acting
                || (await Place(symbol, write: false, cancellationToken)).Any(rows =>
                    IsMovedHere(rows.Dataset)
                    && (
                        rows.Leaves
                        || rows.Outcome == CompanySymbolRowOutcome.ClosedListingUndecided
                    )
                )
            )
                waiting.Add(Key(symbol));
        }
        return waiting;
    }

    private static (Guid EquityListingId, string Ticker) Key(ReusedCompanySymbol symbol) =>
        (symbol.Listing.EquityListingId, symbol.Listing.ListedTicker);

    // The archive names the number of each fail, so the fails import moves those row by row instead.
    private static bool IsMovedHere(CompanySymbolDataset dataset) =>
        dataset != CompanySymbolDataset.FailsToDeliver;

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
        foreach (var start in stored)
        {
            start.CheckedAt = now;
            if (!found.Remove((start.EquityListingId, start.Ticker), out var symbol))
            {
                await Release(start, now, failsFloors, cancellationToken);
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
        foreach (var symbol in found.Values)
        {
            var start = new EquityListingCompanySymbolStart
            {
                EquityListingId = symbol.Listing.EquityListingId,
                Ticker = symbol.Listing.ListedTicker,
                CheckedAt = now,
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
            || start.HeldFrom != symbol.HeldFrom
            || !start.ProvenCusips.SequenceEqual(provenCusips)
        )
            start.RecordedAt = now;
        start.StartsOn = symbol.StartsOn;
        start.Unresolved = symbol.Unresolved;
        start.ClosedEquityListingId = symbol.ClosedListingId;
        start.HeldFrom = symbol.HeldFrom;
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
        start.FailsReadCusips = ProvenCusips(symbol);
        start.OwedBefore = startsOn;
    }

    // A listing whose symbol is no longer a reused one. While the setting is off nothing may be reopened,
    // so a start that owes dates stays until it can pay. One on a listing that retired waits unchanged:
    // the imports map active listings only, so they could not file its dates again.
    private async Task Release(
        EquityListingCompanySymbolStart start,
        DateTime now,
        Dictionary<string, DateTime> failsFloors,
        CancellationToken cancellationToken
    )
    {
        var listed = await _dbContext
            .Set<EquityListing>()
            .AnyAsync(
                listing =>
                    listing.Id == start.EquityListingId
                    && listing.Active
                    && listing.DelistedOn == null,
                cancellationToken
            );
        await RowsOf(start.EquityListingId, start.Ticker).ExecuteDeleteAsync(cancellationToken);
        if (start.OwedBefore != null && !listed)
            return;
        if (start.OwedBefore is { } owed)
        {
            start.StartsOn = null;
            if (!_acts)
            {
                if (start.Unresolved != CompanySymbolUnresolvedReason.NoLongerReused)
                    start.RecordedAt = now;
                start.Unresolved = CompanySymbolUnresolvedReason.NoLongerReused;
                start.ConfirmedAt = null;
                return;
            }
            await Reopen(start, owed, now, failsFloors, cancellationToken);
        }
        _dbContext.Remove(start);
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

    // One listing at a time, in a transaction that keeps the directory still. With the setting on, the
    // CUSIP identity lock keeps the numbers still too, and the issuer rows the writers that hold only
    // those, in the order every writer of several takes them; everything is then read again under them,
    // and a listing whose closed companies changed meanwhile is only listed.
    private async Task<IReadOnlyList<PlacedSymbolRows>> Settle(
        ReusedCompanySymbol expected,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await _issuers.BeginDirectoryIdentityHold(cancellationToken);
        var symbol = expected;
        var write = false;
        if (_acts && expected.StartsOn != null)
        {
            await _issuers.BeginCusipIdentityWrite(cancellationToken);
            var locked = IssuersOf(expected);
            await _issuers.LockIssuersForNoKeyUpdate(locked, cancellationToken);
            symbol = (
                await ReusedCompanySymbols.Load(
                    _dbContext,
                    expected.Listing.EquityListingId,
                    cancellationToken
                )
            ).SingleOrDefault(found => Key(found) == Key(expected));
            write = symbol?.StartsOn != null && !IssuersOf(symbol).Except(locked).Any();
        }
        var start = await _dbContext
            .Set<EquityListingCompanySymbolStart>()
            .SingleOrDefaultAsync(
                row =>
                    row.EquityListingId == expected.Listing.EquityListingId
                    && row.Ticker == expected.Listing.ListedTicker,
                cancellationToken
            );
        if (symbol == null || start == null)
            return [];
        // A row taken before its date is recorded as owed could not be returned.
        write &= start.ConfirmedAt != null && start.OwedBefore == symbol.StartsOn;

        var placed = await Place(symbol, write, cancellationToken);
        if (write)
            Count(start, placed.Where(rows => rows.Leaves && IsMovedHere(rows.Dataset)).ToList());
        await Store(
            symbol,
            write ? placed.Where(rows => !rows.Leaves || !IsMovedHere(rows.Dataset)) : placed,
            cancellationToken
        );
        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _dbContext.ChangeTracker.Clear();
        return placed;
    }

    private static List<Guid> IssuersOf(ReusedCompanySymbol symbol) =>
        [
            symbol.Listing.EquityIssuerId,
            .. symbol.Proven.Select(number => number.ClosedIssuerId).OfType<Guid>().Distinct(),
        ];

    private static void Count(
        EquityListingCompanySymbolStart start,
        IReadOnlyCollection<PlacedSymbolRows> taken
    )
    {
        if (taken.Count == 0)
            return;
        int Rows(CompanySymbolRowOutcome outcome) =>
            taken.Where(rows => rows.Outcome == outcome).Sum(rows => rows.Dates.Count);
        var first = taken.Min(rows => rows.Dates[0]);
        if (!(start.WithdrawnFrom <= first))
            start.WithdrawnFrom = first;
        start.MovedRows += Rows(CompanySymbolRowOutcome.Moves);
        start.IdenticalDuplicates += Rows(CompanySymbolRowOutcome.IdenticalDuplicate);
        start.ConflictingDuplicates += Rows(CompanySymbolRowOutcome.ConflictingDuplicate);
    }

    private async Task<List<PlacedSymbolRows>> Place(
        ReusedCompanySymbol symbol,
        bool write,
        CancellationToken cancellationToken
    )
    {
        var spans = symbol
            .Numbers.Select(number => new FailToDeliverCusipSpan
            {
                Cusip = number.Cusip,
                FirstSettledOn = number.FirstSettledOn,
                LastSettledOn = number.LastSettledOn,
            })
            .ToList();
        var destinations = new Dictionary<Guid, DestinationStarts>();
        if (symbol.StartsOn != null)
            foreach (
                var listingId in symbol
                    .Proven.Select(number => number.ClosedListingId)
                    .OfType<Guid>()
                    .Distinct()
            )
                destinations[listingId] = await _destinations.Load(
                    listingId,
                    symbol.Listing.ListedTicker,
                    spans,
                    cancellationToken
                );
        var plan = new CompanySymbolRowPlan(symbol, destinations);
        // The fails import goes by each row's own number, whatever the closed listing's starts say.
        var failsPlan = new CompanySymbolRowPlan(
            symbol,
            destinations.Keys.ToDictionary(listingId => listingId, _ => new DestinationStarts())
        );
        var placed = new List<PlacedSymbolRows>();
        foreach (var dataset in _datasets)
            placed.AddRange(
                IsMovedHere(dataset.Dataset)
                    ? await dataset.Place(plan, write, cancellationToken)
                    : await dataset.Place(failsPlan, write: false, cancellationToken)
            );
        return placed;
    }

    private IQueryable<EquityListingCompanySymbolRows> RowsOf(Guid listingId, string ticker) =>
        _dbContext
            .Set<EquityListingCompanySymbolRows>()
            .Where(rows => rows.EquityListingId == listingId && rows.Ticker == ticker);

    // Written only when something changed, so a repeated refresh leaves the preview as it is.
    private async Task Store(
        ReusedCompanySymbol symbol,
        IEnumerable<PlacedSymbolRows> placed,
        CancellationToken cancellationToken
    )
    {
        var (listingId, ticker) = Key(symbol);
        var stored = (await RowsOf(listingId, ticker).ToListAsync(cancellationToken)).ToLookup(
            rows => (rows.Dataset, rows.Outcome, rows.ClosedEquityListingId)
        );
        var kept = new HashSet<Guid>();
        foreach (var rows in placed)
        {
            var same = stored[(rows.Dataset, rows.Outcome, rows.ClosedListingId)].FirstOrDefault();
            if (same == null)
            {
                same = new EquityListingCompanySymbolRows
                {
                    EquityListingId = listingId,
                    Ticker = ticker,
                    Dataset = rows.Dataset,
                    Outcome = rows.Outcome,
                    ClosedEquityListingId = rows.ClosedListingId,
                };
                _dbContext.Add(same);
            }
            if (!same.Dates.SequenceEqual(rows.Dates))
                same.Dates = [.. rows.Dates];
            kept.Add(same.Id);
        }
        _dbContext.RemoveRange(
            stored.SelectMany(group => group).Where(rows => !kept.Contains(rows.Id))
        );
    }
}
