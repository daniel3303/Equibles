using System.Linq.Expressions;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic;

public partial class EquityIdentityManager
{
    /// <summary>
    /// Advances the decision version of watched numbers whose alias or issuer the caller changes by its
    /// own statements, inside its transaction and under the locks of their issuers.
    /// </summary>
    /// <param name="ends">No alias stands behind the numbers any more, so they are no longer watched.</param>
    public static Task<int> AdvanceLateSeries(
        EquiblesFinancialDbContext context,
        Expression<Func<LateCusipSeries, bool>> which,
        bool ends,
        CancellationToken cancellationToken = default
    ) =>
        context
            .Set<LateCusipSeries>()
            .Where(which)
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(row => row.DecisionVersion, row => row.DecisionVersion + 1)
                        .SetProperty(row => row.IsActive, row => row.IsActive && !ends)
                        .SetProperty(row => row.IsConverted, row => row.IsConverted && !ends),
                cancellationToken
            );

    // An alias goes with the watch on its number: it is the main share's own again, or another class's.
    private async Task RemoveCusipAlias(EquityIssuerCusipAlias alias)
    {
        _commonStockRepository.DeleteCusipAlias(alias);
        await EndLateSeries(alias);
    }

    private async Task EndLateSeries(EquityIssuerCusipAlias alias)
    {
        if (await FindLateSeries(alias) is not { } series)
            return;
        series.IsActive = false;
        series.IsConverted = false;
        series.DecisionVersion++;
    }

    // What follows the issuer's earlier numbers changes with its main one; the quarter pass finds the new
    // number's first day in the archive and extends their chains.
    private async Task AdvanceOwnLateSeries(Guid issuerId)
    {
        var watched = await _commonStockRepository
            .GetLateCusipSeries()
            .Where(row => row.EquityIssuerId == issuerId && row.IsActive && row.IsConverted)
            .ToListAsync();
        // One that ended in this write is still active in the database.
        foreach (var series in watched.Where(row => row.IsActive))
            series.DecisionVersion++;
    }

    private async Task StageLateSeries(
        EquityIssuerCusipAlias alias,
        string mainCusip,
        ProvenPredecessor predecessor
    )
    {
        // The main share's own number under an earlier symbol was never replaced.
        if (predecessor.Proof == CusipHandoverProof.SameNumber)
        {
            await EndLateSeries(alias);
            return;
        }
        if (predecessor.LastSettledOn is not { } last)
            return;

        var series = await FindLateSeries(alias);
        var known =
            series == null ? [] : ChainedCusip.Read(series.ChainCusips, series.ChainStartsOn);
        var chain = ConvertedCusipChain.AtConversion(
            new CusipHandoverHop(null, predecessor.NextCusip, predecessor.NextStartsOn),
            predecessor.Chain.Count > 0 ? predecessor.Chain : known,
            mainCusip?.ToUpperInvariant()
        );
        if (series == null)
            _commonStockRepository.AddLateCusipSeries(
                series = new LateCusipSeries
                {
                    EquityIssuerId = alias.EquityIssuerId,
                    Cusip = alias.Cusip.ToUpperInvariant(),
                }
            );
        else
            series.DecisionVersion++;

        // Nothing read for another chain or another last day says that a quarter-end is ready.
        if (series.LastSettledOn != last || !chain.Numbers.SequenceEqual(known))
            series.StopsBefore = LateCusipCandidate.FirstQuarterAfter(last);
        series.IsActive = true;
        series.IsConverted = true;
        series.Describe(LateCusipCandidate.After(series.Cusip, last, chain.Numbers), chain.Status);
    }

    private Task<LateCusipSeries> FindLateSeries(EquityIssuerCusipAlias alias)
    {
        var cusip = alias.Cusip.ToUpperInvariant();
        return _commonStockRepository
            .GetLateCusipSeries()
            .SingleOrDefaultAsync(row =>
                row.EquityIssuerId == alias.EquityIssuerId && row.Cusip == cusip
            );
    }
}
