using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>Loads the release checks a reader of one issuer's revenue passes on.</summary>
public static class FirstFiledReleaseCheckReader
{
    /// <summary>Null for a host that shows no quarter as first filed.</summary>
    public static async Task<FirstFiledReleaseChecks> Load(
        AsFirstFiledRevenueQuarterOptIn optIn,
        ReleaseStatedRevenueRepository statedRevenueRepository,
        ReleaseStatementFigureRepository releaseFigureRepository,
        Guid issuerId,
        CancellationToken cancellationToken = default
    )
    {
        if (optIn == null)
            return null;
        if (statedRevenueRepository == null)
            return FirstFiledReleaseChecks.NoStore;

        var stated = await statedRevenueRepository
            .GetByIssuerId(issuerId)
            // What an earlier rule read proves nothing: the year counts as not looked up until the lane reads it again.
            .Where(row => row.Version == ReleaseStatedRevenue.CurrentVersion)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var concepts);
        var tags = concepts.Select(concept => concept.Tag).ToList();
        var figures =
            releaseFigureRepository == null
                ? []
                : await releaseFigureRepository
                    .GetByIssuerId(issuerId)
                    .Where(figure => tags.Contains(figure.FinancialConcept.Tag))
                    .AsNoTracking()
                    .ToListAsync(cancellationToken);
        return new FirstFiledReleaseChecks(stated, figures, optIn.ShowsUnchecked);
    }
}
