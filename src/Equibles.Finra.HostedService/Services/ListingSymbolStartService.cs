using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Finra.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Records, for each active US listing whose symbol another issuer stated on its SEC cover pages,
/// the date the symbol started naming the listing (<see cref="ListingSymbolStartRule"/>). The FINRA
/// imports map today's symbols onto every historical file, so without the start a recycled symbol
/// files its earlier holder's history under the listing that holds it now. A start that holds
/// across two refreshes withdraws the daily short-volume, short-interest and weekly off-exchange rows
/// already filed before it; a withdrawn start that lifts has those dates read again.
/// </summary>
[Service]
public class ListingSymbolStartService
{
    public const string EvidenceSource = "sec-cover-page-earlier-holder";

    private readonly ListingSymbolStartDeriver _deriver;
    private readonly EquityListingSymbolStartRepository _starts;
    private readonly DailyShortVolumeRepository _shortVolumes;
    private readonly ShortInterestRepository _shortInterest;
    private readonly OffExchangeVolumeRepository _offExchangeVolumes;
    private readonly FinraImportPartitionRepository _partitions;
    private readonly FinraListingCoverageRepository _coverage;
    private readonly ReusedFundSymbolService _fundSymbols;
    private readonly ReusedCompanySymbolService _companySymbols;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ListingSymbolStartService> _logger;

    public ListingSymbolStartService(
        ListingSymbolStartDeriver deriver,
        EquityListingSymbolStartRepository starts,
        DailyShortVolumeRepository shortVolumes,
        ShortInterestRepository shortInterest,
        OffExchangeVolumeRepository offExchangeVolumes,
        FinraImportPartitionRepository partitions,
        FinraListingCoverageRepository coverage,
        ReusedFundSymbolService fundSymbols,
        ReusedCompanySymbolService companySymbols,
        TimeProvider timeProvider,
        ILogger<ListingSymbolStartService> logger
    )
    {
        _deriver = deriver;
        _starts = starts;
        _shortVolumes = shortVolumes;
        _shortInterest = shortInterest;
        _offExchangeVolumes = offExchangeVolumes;
        _partitions = partitions;
        _coverage = coverage;
        _fundSymbols = fundSymbols;
        _companySymbols = companySymbols;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Re-derives every start from today's rows and evidence, stores the difference, and withdraws
    /// the rows filed before each start that held since the previous refresh.
    /// </summary>
    /// <returns>The number of listings with a recorded start after the refresh.</returns>
    public async Task<int> Refresh(CancellationToken cancellationToken)
    {
        // A listing whose current symbol has an unresolved owed daily backfill range may hold
        // only its recent 45-session island alongside older rows, which looks like a >30-day gap
        // and would trigger a false withdrawal before deep backfill completes.
        var unresolvedClaims = (
            await _coverage
                .GetOwed(ShortVolumeImportService.Dataset)
                .Select(row => new { row.EquityListingId, row.SourceTicker })
                .ToListAsync(cancellationToken)
        )
            .Select(row => (row.EquityListingId, row.SourceTicker))
            .ToHashSet();
        var recorded = (
            await _starts.GetBySource(EvidenceSource).ToListAsync(cancellationToken)
        ).ToDictionary(row => (row.EquityListingId, row.Ticker));
        var found = await _deriver.Derive(recorded, onlyListingId: null, cancellationToken);
        var eligibleFound = found
            .Where(entry => !unresolvedClaims.Contains((entry.Key.ListingId, entry.Key.Ticker)))
            .ToList();
        foreach (
            var ((listingId, ticker), start) in eligibleFound.Where(e =>
                e.Value.EarlierRows != null
            )
        )
            _logger.LogInformation(
                "Symbol {Ticker} names listing {ListingId} from {StartsOn}; {Earlier} stored daily short-volume rows under it are dated earlier",
                ticker,
                listingId,
                start.Derivation.StartsOn,
                start.EarlierRows
            );

        var derived = eligibleFound.ToDictionary(
            entry => entry.Key,
            entry => entry.Value.Derivation
        );
        await Store(derived, recorded.Values, unresolvedClaims, cancellationToken);
        return derived.Count
            + recorded.Values.Count(row =>
                unresolvedClaims.Contains((row.EquityListingId, row.Ticker))
            );
    }

    private async Task Store(
        IReadOnlyDictionary<(Guid, string), ListingSymbolStartRule.Derivation> derived,
        IReadOnlyCollection<EquityListingSymbolStart> stored,
        IReadOnlySet<(Guid EquityListingId, string Ticker)> unresolvedClaims,
        CancellationToken cancellationToken
    )
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var eligibleStored = stored
            .Where(row => !unresolvedClaims.Contains((row.EquityListingId, row.Ticker)))
            .ToList();
        await using var transaction = await _starts.BeginTransaction(cancellationToken);

        // A start whose evidence went lifts. Dates it kept from its listing — even before any
        // withdrawal occurred — are marked owed on FinraListingCoverage and reopened for filtered scopes.
        var lifted = eligibleStored
            .Where(row => !derived.ContainsKey((row.EquityListingId, row.Ticker)))
            .ToList();
        foreach (var row in lifted)
            await ReopenLift(row, now, cancellationToken);
        _starts.Delete(lifted);

        // A start that moved waits a refresh before any withdrawal; one that held since the
        // previous refresh withdraws whatever is still filed before it.
        var held = new List<EquityListingSymbolStart>();
        foreach (
            var row in eligibleStored.Where(row =>
                derived.ContainsKey((row.EquityListingId, row.Ticker))
            )
        )
        {
            var start = derived[(row.EquityListingId, row.Ticker)];
            if (row.StartsOn != start.StartsOn)
            {
                if (start.StartsOn < row.StartsOn)
                    await ReopenRange(
                        row,
                        start.StartsOn,
                        row.StartsOn.AddDays(-1),
                        now,
                        cancellationToken
                    );
                row.StartsOn = start.StartsOn;
                row.RecordedAt = now;
            }
            else
            {
                held.Add(row);
            }
            row.EarlierHolderFrom = start.EarlierHolder.Start;
            row.EarlierHolderThrough = start.EarlierHolder.End;
        }

        var storedKeys = eligibleStored
            .Select(row => (row.EquityListingId, row.Ticker))
            .ToHashSet();
        foreach (
            var ((listingId, ticker), start) in derived.Where(entry =>
                !storedKeys.Contains(entry.Key)
            )
        )
        {
            _starts.Add(
                new EquityListingSymbolStart
                {
                    EquityListingId = listingId,
                    Ticker = ticker,
                    StartsOn = start.StartsOn,
                    EarlierHolderFrom = start.EarlierHolder.Start,
                    EarlierHolderThrough = start.EarlierHolder.End,
                    EvidenceSource = EvidenceSource,
                    RecordedAt = now,
                }
            );
        }

        await _starts.SaveChanges();
        // A fund's rows from before its start can still move to the company they belong to, and so can a
        // company's; withdrawn here first, they would be lost to it.
        var waiting = (await _fundSymbols.LoadWaiting(cancellationToken)).ToHashSet();
        waiting.UnionWith(
            await _companySymbols.LoadWaiting(
                [.. held.Select(row => (row.EquityListingId, row.Ticker))],
                cancellationToken
            )
        );
        foreach (var row in held.Where(row => !waiting.Contains((row.EquityListingId, row.Ticker))))
            await Withdraw(row, cancellationToken);
        await _starts.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
    }

    // Only rows filed under the start's own symbol go: a renamed line's rows under its earlier
    // symbol are its own history. Each dataset goes by the date its import admits the listing on;
    // a week counts from its last day.
    private async Task Withdraw(EquityListingSymbolStart start, CancellationToken cancellationToken)
    {
        var lastWeekBefore = start.StartsOn.AddDays(-6);
        DateOnly?[] firsts =
        [
            await Withdraw(
                start,
                "daily short-volume",
                _shortVolumes
                    .GetHistoryByListingId(start.EquityListingId)
                    .Where(row => row.ListedTicker == start.Ticker && row.Date < start.StartsOn),
                row => row.Date,
                cancellationToken
            ),
            await Withdraw(
                start,
                "short-interest",
                _shortInterest
                    .GetHistoryByListingId(start.EquityListingId)
                    .Where(row =>
                        row.ListedTicker == start.Ticker && row.SettlementDate < start.StartsOn
                    ),
                row => row.SettlementDate,
                cancellationToken,
                dates => _fundSymbols.RecordSettlements(dates, cancellationToken)
            ),
            await Withdraw(
                start,
                "weekly off-exchange",
                _offExchangeVolumes
                    .GetHistoryByListingId(start.EquityListingId)
                    .Where(row =>
                        row.ListedTicker == start.Ticker && row.WeekStartDate < lastWeekBefore
                    ),
                row => row.WeekStartDate,
                cancellationToken
            ),
        ];
        // The first withdrawn date only moves earlier: the lift reopens from it.
        if (firsts.Min() is { } first && !(start.WithdrawnFrom <= first))
            start.WithdrawnFrom = first;
    }

    private async Task<DateOnly?> Withdraw<TRow>(
        EquityListingSymbolStart start,
        string dataset,
        IQueryable<TRow> rows,
        Expression<Func<TRow, DateOnly>> date,
        CancellationToken cancellationToken,
        Func<IQueryable<DateOnly>, Task> beforeWithdrawal = null
    )
    {
        var dates = rows.Select(date);
        if (!await dates.AnyAsync(cancellationToken))
            return null;

        var first = await dates.MinAsync(cancellationToken);
        if (beforeWithdrawal != null)
            await beforeWithdrawal(dates);
        var withdrawn = await rows.ExecuteDeleteAsync(cancellationToken);
        _logger.LogInformation(
            "Withdrew {Count} {Dataset} rows filed under {Ticker} on listing {ListingId} before its symbol start {StartsOn}",
            withdrawn,
            dataset,
            start.Ticker,
            start.EquityListingId,
            start.StartsOn
        );
        return first;
    }

    private async Task ReopenLift(
        EquityListingSymbolStart start,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var from = start.WithdrawnFrom ?? ShortVolumeImportService.FirstConsolidatedFileDate;
        var through = start.StartsOn.AddDays(-1);
        if (from > through)
            return;

        await ReopenRange(start, from, through, now, cancellationToken);
    }

    private async Task ReopenRange(
        EquityListingSymbolStart start,
        DateOnly from,
        DateOnly through,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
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
        _logger.LogInformation(
            "Symbol start {StartsOn} of {Ticker} on listing {ListingId} lifted or moved earlier; marked {From}..{Through} owed and reopened {Count} filtered partitions",
            start.StartsOn,
            start.Ticker,
            start.EquityListingId,
            from,
            through,
            reopened
        );
    }
}
