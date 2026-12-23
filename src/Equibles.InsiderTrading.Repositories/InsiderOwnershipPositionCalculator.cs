using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Repositories;

/// <summary>
/// Each insider's position in an issuer from their Forms 3, 4 and 5: the newest filing's closing
/// balance per bucket, restated onto today's split basis. GetInsiderOwnership and the unified holder
/// list read it, so the two never disagree on an insider's holding.
/// </summary>
public class InsiderOwnershipPositionCalculator
{
    private readonly InsiderTransactionRepository _transactionRepository;

    public InsiderOwnershipPositionCalculator(InsiderTransactionRepository transactionRepository)
    {
        _transactionRepository = transactionRepository;
    }

    /// <summary>Every insider's position from their newest filing, unordered.</summary>
    public async Task<List<InsiderOwnershipPosition>> GetCurrentPositions(
        EquityIssuer stock,
        List<StockSplit> splits,
        CancellationToken cancellationToken = default
    )
    {
        // Materialize every row before ranking: each sits on its own split basis.
        var rows = await GetCurrentPositionRows(stock, cancellationToken);
        return rows.GroupBy(t => t.InsiderOwnerId)
            .Select(group => Build([.. group], splits))
            .ToList();
    }

    /// <summary>
    /// Every actual-share row of each insider's newest filing for the issuer, with the owner. A
    /// row without an accession number degrades to the insider's single newest row, and a joint
    /// filing never leaks another owner's rows in.
    /// </summary>
    public Task<List<InsiderTransaction>> GetCurrentPositionRows(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    ) =>
        _transactionRepository.ReadInOneSnapshot(
            snapshotCancellationToken => ReadCurrentPositionRows(stock, snapshotCancellationToken),
            cancellationToken
        );

    private async Task<List<InsiderTransaction>> ReadCurrentPositionRows(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        // The database orders the rows, so a row without an accession number ranks first the way
        // every other current-position read ranks it.
        var newestDayRows = await _transactionRepository
            .GetNewestDayRows(stock.Id)
            .Select(t => new
            {
                t.InsiderOwnerId,
                t.Id,
                t.AccessionNumber,
            })
            .ToListAsync(cancellationToken);
        var newest = new Dictionary<Guid, (Guid Id, string AccessionNumber)>();
        foreach (var row in newestDayRows)
            newest.TryAdd(row.InsiderOwnerId, (row.Id, row.AccessionNumber));
        if (newest.Count == 0)
            return [];
        // A caller can reuse its context after a write commits. Tracked rows or owners would
        // then carry the previous snapshot's values into the rebuilt holder list.
        var rows = await _transactionRepository
            .GetCurrentPositionRows(
                stock.Id,
                newest.Values.Select(key => key.Id).ToList(),
                newest
                    .Values.Select(key => key.AccessionNumber)
                    .OfType<string>()
                    .Distinct()
                    .ToList()
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return rows.Where(row =>
                newest.TryGetValue(row.InsiderOwnerId, out var key)
                && (
                    row.Id == key.Id
                    || (row.AccessionNumber != null && row.AccessionNumber == key.AccessionNumber)
                )
            )
            .ToList();
    }

    /// <summary>
    /// Each insider's position from the filing before the one <paramref name="current"/> reads,
    /// keyed by insider. An insider whose newest filing has no accession number, or who has no
    /// earlier filing, has none.
    /// </summary>
    public async Task<Dictionary<Guid, InsiderOwnershipPosition>> GetPreviousPositions(
        EquityIssuer stock,
        IReadOnlyCollection<InsiderOwnershipPosition> current,
        List<StockSplit> splits,
        CancellationToken cancellationToken = default
    )
    {
        var currentAccessions = current
            .Where(position => position.Anchor.AccessionNumber != null)
            .ToDictionary(
                position => position.Anchor.InsiderOwnerId,
                position => position.Anchor.AccessionNumber
            );
        if (currentAccessions.Count == 0)
            return [];
        var filings = await _transactionRepository
            .GetFilingKeys(stock.Id)
            .ToListAsync(cancellationToken);
        var previous = filings
            .Where(filing => currentAccessions.ContainsKey(filing.InsiderOwnerId))
            .GroupBy(filing => filing.InsiderOwnerId)
            .Select(group =>
                group
                    .OrderByDescending(filing => filing.TransactionDate)
                    .ThenByDescending(filing => filing.FilingDate)
                    .ThenByDescending(filing => filing.AccessionNumber, StringComparer.Ordinal)
                    .SkipWhile(filing => filing.AccessionNumber != currentAccessions[group.Key])
                    .Skip(1)
                    .FirstOrDefault()
            )
            .OfType<InsiderFilingKey>()
            .ToList();
        if (previous.Count == 0)
            return [];
        var wanted = previous
            .Select(filing => (filing.InsiderOwnerId, filing.AccessionNumber))
            .ToHashSet();
        var rows = await _transactionRepository
            .GetFilingRows(
                stock.Id,
                previous.Select(filing => filing.AccessionNumber).Distinct().ToList()
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return rows.Where(row => wanted.Contains((row.InsiderOwnerId, row.AccessionNumber)))
            .GroupBy(row => row.InsiderOwnerId)
            .ToDictionary(group => group.Key, group => Build([.. group], splits));
    }

    /// <summary>
    /// One insider's position from one filing's rows: the closing row of each balance the filing
    /// reports (<see cref="InsiderPositionBalances"/>), restated onto today's split basis and summed
    /// per nature. The anchor is the filing's overall last row.
    /// </summary>
    public static InsiderOwnershipPosition Build(
        List<InsiderTransaction> rows,
        List<StockSplit> splits
    )
    {
        var ordered = rows.OrderByDescending(t => t.TransactionDate)
            .ThenByDescending(t => t.FilingDate)
            .ThenByDescending(t => t.AccessionNumber, StringComparer.Ordinal)
            .ThenByDescending(t => t.TransactionOrder)
            .ThenByDescending(t => t.Id)
            .ToList();

        var balances = InsiderPositionBalances.Resolve(rows);
        long direct = 0;
        long indirect = 0;
        foreach (var closing in balances.Rows)
        {
            var adjusted = SplitAdjustment.AdjustShareCount(
                closing.SharesOwnedAfter,
                closing.TransactionDate,
                splits
            );
            if (closing.OwnershipNature == OwnershipNature.Direct)
                direct += adjusted;
            else
                indirect += adjusted;
        }

        return new InsiderOwnershipPosition(ordered[0], direct, indirect)
        {
            IndirectBalancesAmbiguous = balances.IndirectAmbiguous,
            LastTransaction = ordered.FirstOrDefault(row =>
                row.TransactionCode != TransactionCode.Holding
                && row.TransactionCode != TransactionCode.IngestMarker
            ),
        };
    }
}
