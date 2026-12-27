using Equibles.CommonStocks.Data.Helpers;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The splits that moved a company's share count: those of its main line, which the current count is restated with too.
/// </summary>
internal sealed class ShareCountSplitReader(StockSplitRepository stockSplits)
{
    public async Task<ILookup<Guid, StockSplit>> Read(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return Enumerable.Empty<StockSplit>().ToLookup(split => split.EquityIssuerId);
        var rows = await stockSplits
            .GetAll()
            .AsNoTracking()
            .Where(split => issuerIds.Contains(split.EquityIssuerId))
            .Select(split => new
            {
                Split = split,
                MainTicker = split.Issuer.Presentation == null
                    ? null
                    : UsEquityDirectory.MainLine(split.Issuer).Ticker,
            })
            .ToListAsync(cancellationToken);
        return rows.Where(row =>
                row.Split.PriceSeriesTicker == null || row.Split.PriceSeriesTicker == row.MainTicker
            )
            .Select(row => row.Split)
            .Where(split => !FactSplitScope.Refutes(FactSplitKind.ObservedShareCount, split))
            .ToLookup(split => split.EquityIssuerId);
    }
}
