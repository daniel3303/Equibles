using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Repositories;

/// <summary>
/// Each insider's position in an issuer from their Forms 3, 4 and 5: the closing balance per bucket
/// of the newest filing read with the original and amendments it belongs to
/// (<see cref="InsiderFilingFamilies"/>), restated onto today's split basis. GetInsiderOwnership and the unified holder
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
    /// Every actual-share row of each insider's newest filing for the issuer and of the original or
    /// amendments beside it, with the owner. Amended trades left unresolved are out. A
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
        var families = await InsiderFilingFamilies.Load(
            _transactionRepository.GetByIssuerId(stock.Id),
            newest.Values.Select(key => key.AccessionNumber).OfType<string>().ToList(),
            cancellationToken
        );
        // A caller can reuse its context after a write commits. Tracked rows or owners would
        // then carry the previous snapshot's values into the rebuilt holder list.
        var rows = await _transactionRepository
            .GetCurrentPositionRows(
                stock.Id,
                newest.Values.Select(key => key.Id).ToList(),
                families.Values.SelectMany(family => family).Distinct().ToList()
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return rows.Where(row =>
                newest.TryGetValue(row.InsiderOwnerId, out var key)
                && (
                    key.AccessionNumber == null
                        ? row.Id == key.Id
                        : IsCounted(row, families[key.AccessionNumber])
                )
            )
            .ToList();
    }

    private static bool IsCounted(InsiderTransaction row, HashSet<string> family) =>
        row.AccessionNumber != null
        && family.Contains(row.AccessionNumber)
        && !InsiderFilingFamilies.IsUnresolved(row, family);

    /// <summary>
    /// Each insider's position from the filing before the ones <paramref name="current"/> reads, with
    /// its own original or amendments, keyed by insider. An insider whose newest filing has no accession number, or who has no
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
        var transactions = _transactionRepository.GetByIssuerId(stock.Id);
        var currentFamilies = await InsiderFilingFamilies.Load(
            transactions,
            currentAccessions.Values,
            cancellationToken
        );
        var previous = filings
            .Where(filing => currentAccessions.ContainsKey(filing.InsiderOwnerId))
            .GroupBy(filing => filing.InsiderOwnerId)
            .Select(group =>
                group
                    .OrderByDescending(filing => filing.TransactionDate)
                    .ThenByDescending(filing => filing.FilingDate)
                    .ThenByDescending(filing => filing.AccessionNumber, StringComparer.Ordinal)
                    .SkipWhile(filing => filing.AccessionNumber != currentAccessions[group.Key])
                    .FirstOrDefault(filing =>
                        !currentFamilies[currentAccessions[group.Key]]
                            .Contains(filing.AccessionNumber)
                    )
            )
            .OfType<InsiderFilingKey>()
            .ToList();
        if (previous.Count == 0)
            return [];
        var families = await InsiderFilingFamilies.Load(
            transactions,
            previous.Select(filing => filing.AccessionNumber).ToList(),
            cancellationToken
        );
        var wanted = previous.ToDictionary(
            filing => filing.InsiderOwnerId,
            filing => families[filing.AccessionNumber]
        );
        var rows = await _transactionRepository
            .GetFilingRows(
                stock.Id,
                families.Values.SelectMany(family => family).Distinct().ToList()
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return rows.Where(row =>
                wanted.TryGetValue(row.InsiderOwnerId, out var family) && IsCounted(row, family)
            )
            .GroupBy(row => row.InsiderOwnerId)
            .ToDictionary(group => group.Key, group => Build([.. group], splits));
    }

    /// <summary>
    /// One insider's position from the rows of one filing, or of an original and its amendments: the
    /// closing row of each balance they report (<see cref="InsiderPositionBalances"/>,
    /// <see cref="InsiderFamilyBalances"/>), restated onto today's split basis and summed per nature.
    /// The anchor is their overall last row.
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

        var balances = InsiderFamilyBalances.Resolve(rows);
        long direct = 0;
        long indirect = 0;
        long inDoubt = 0;
        foreach (var closing in balances.Rows)
        {
            var adjusted = SplitAdjustment.AdjustShareCount(
                closing.SharesOwnedAfter,
                closing.TransactionDate,
                splits
            );
            inDoubt += SplitAdjustment.AdjustShareCount(
                balances.InDoubt.GetValueOrDefault(closing.Id),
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
            SharesInDoubt = inDoubt,
            LastTransaction = ordered.FirstOrDefault(row =>
                row.TransactionCode != TransactionCode.Holding
                && row.TransactionCode != TransactionCode.IngestMarker
            ),
        };
    }
}
