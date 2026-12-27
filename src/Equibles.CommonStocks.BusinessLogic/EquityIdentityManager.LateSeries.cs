using System.Linq.Expressions;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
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

    // The merge owns both issuer locks and drops the retired issuer's verdicts. A collision can
    // keep the survivor's candidate row, whose decisions cannot stand in for the alias's proof.
    internal static async Task AdvanceMergedLateSeries(
        EquiblesFinancialDbContext context,
        EquityIssuerRepository issuers,
        Guid survivorId,
        IReadOnlyList<string> moved,
        IReadOnlyList<(string Cusip, bool Changed)> promotions,
        CancellationToken cancellationToken
    )
    {
        if (moved.Count == 0 && promotions.Count == 0)
            return;
        var current = promotions.Select(change => change.Cusip).ToList();
        var changed = promotions.Any(change => change.Changed);
        await AdvanceLateSeries(
            context,
            row =>
                row.EquityIssuerId == survivorId
                && (
                    moved.Contains(row.Cusip)
                    || (row.IsActive && current.Contains(row.Cusip))
                    || (changed && row.IsActive && row.IsConverted)
                ),
            ends: false,
            cancellationToken
        );
        var affected = await context
            .Set<LateCusipSeries>()
            .Where(row =>
                row.EquityIssuerId == survivorId
                && (moved.Contains(row.Cusip) || current.Contains(row.Cusip))
            )
            .ToListAsync(cancellationToken);
        if (affected.Count == 0)
            return;

        var main = await issuers
            .GetIssuerRows()
            .Where(issuer => issuer.Id == survivorId)
            .Select(issuer => UsEquityDirectory.MainLine(issuer).Security.Cusip)
            .SingleAsync(cancellationToken);
        var aliases = await context
            .Set<EquityIssuerCusipAlias>()
            .Where(row =>
                row.EquityIssuerId == survivorId
                && row.ProofKind != null
                && row.ProofKind != CusipHandoverProof.SameNumber
            )
            .Select(row => row.Cusip.ToUpper())
            .ToListAsync(cancellationToken);
        var documented = await issuers
            .GetDocumentedHandovers(survivorId)
            .ToListAsync(cancellationToken);
        var invalid = new List<Guid>();
        foreach (var row in affected)
        {
            if (
                current.Contains(row.Cusip)
                || string.Equals(main, row.Cusip, StringComparison.OrdinalIgnoreCase)
            )
            {
                row.IsActive = false;
                row.IsConverted = false;
                continue;
            }
            if (!aliases.Contains(row.Cusip) || documented.Contains(row.Cusip))
                continue;
            row.IsActive = true;
            row.IsConverted = true;
            row.ChainStatus = LateCusipChainStatus.Unproven;
            row.StopsBefore = LateCusipCandidate.FirstElapsed(row.LastSettledOn, DateTime.UtcNow);
            invalid.Add(row.Id);
        }
        if (invalid.Count > 0)
            await issuers.DiscardLateCusipQuarters(invalid.ToArray(), cancellationToken);
    }

    // An alias goes with the watch on its number: it is the main share's own again, or another class's.
    private async Task RemoveCusipAlias(EquityIssuerCusipAlias alias)
    {
        _commonStockRepository.DeleteCusipAlias(alias);
        await EndLateSeries(alias.EquityIssuerId, alias.Cusip);
    }

    private async Task EndLateSeries(Guid issuerId, string cusip)
    {
        // Promotion and alias removal can name the same tracked row in a single identity write.
        if (await FindLateSeries(issuerId, cusip) is not { IsActive: true } series)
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
        DateOnly? previousLast,
        string mainCusip,
        ProvenPredecessor predecessor
    )
    {
        // The main share's own number under an earlier symbol was never replaced.
        if (predecessor.Proof == CusipHandoverProof.SameNumber)
        {
            await EndLateSeries(alias.EquityIssuerId, alias.Cusip);
            return;
        }

        var series = await FindLateSeries(alias.EquityIssuerId, alias.Cusip);
        var known =
            series == null ? [] : ChainedCusip.Read(series.ChainCusips, series.ChainStartsOn);
        var chain = ConvertedCusipChain.AtConversion(
            predecessor,
            known,
            series?.LastSettledOn,
            previousLast,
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
        {
            // Decisions made as a candidate cannot outlive a disputed conversion. Waiting for the
            // quarter pass would invalidate the same decisions a second time.
            if (chain.Status != LateCusipChainStatus.Complete)
                await _commonStockRepository.DiscardLateCusipQuarters([series.Id]);
            series.DecisionVersion++;
        }

        // Nothing read for another chain or another last day says that a quarter-end is ready.
        if (
            chain.Status != LateCusipChainStatus.Complete
            || series.LastSettledOn != chain.LastSettledOn
            || !chain.Numbers.SequenceEqual(known)
        )
            series.StopsBefore = LateCusipCandidate.FirstElapsed(
                chain.LastSettledOn,
                DateTime.UtcNow
            );
        series.IsActive = true;
        series.IsConverted = true;
        series.Describe(chain.Dated(series.Cusip), chain);
    }

    private Task<LateCusipSeries> FindLateSeries(Guid issuerId, string number)
    {
        var cusip = number.ToUpperInvariant();
        return _commonStockRepository
            .GetLateCusipSeries()
            .SingleOrDefaultAsync(row => row.EquityIssuerId == issuerId && row.Cusip == cusip);
    }
}
