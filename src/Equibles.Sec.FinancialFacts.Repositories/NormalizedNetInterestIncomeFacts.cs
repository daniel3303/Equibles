using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Normalized net interest income loader (<see cref="NormalizedNetInterestIncome"/>). Shared by fact,
/// comparison, statement, web tab and host readers so every normalized <c>net-interest-income</c> read
/// applies the same exact gross-as-net veto and replacement rules with one batched query over the seven
/// evidence tags.
/// </summary>
public static class NormalizedNetInterestIncomeFacts
{
    /// <summary>
    /// Normalize <paramref name="facts"/> for <paramref name="lineConceptIds"/> (the net-interest-income alias)
    /// against each issuer's consolidated history of <see cref="NormalizedNetInterestIncome.EvidenceTags"/>,
    /// respecting the repository's knowledge date (<see cref="FinancialFactRepository.KnownOn"/>).
    /// Non-net-interest facts pass through untouched. Makes no database queries when <paramref name="facts"/>
    /// holds no consolidated duration facts under <paramref name="lineConceptIds"/>.
    /// </summary>
    public static async Task<NormalizedNetInterestIncome.Reading> Read(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlySet<Guid> lineConceptIds,
        DocumentType formFilter = null,
        CancellationToken cancellationToken = default
    )
    {
        if (issuerIds.Count == 0 || facts.Count == 0 || lineConceptIds.Count == 0)
            return NormalizedNetInterestIncome.Unchanged(facts);

        var readIssuerIds = facts
            .Where(f =>
                lineConceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
                && f.DimensionsKey == ""
                && !NormalizedNetInterestIncome.IsDerived(f)
            )
            .Select(f => f.EquityIssuerId)
            .Where(issuerIds.Contains)
            .Distinct()
            .ToList();
        if (readIssuerIds.Count == 0)
            return NormalizedNetInterestIncome.Unchanged(facts);

        var lines = await financialFactRepository.ResolveUsGaap(
            NormalizedNetInterestIncome.EvidenceTags,
            cancellationToken
        );
        if (lines.Count == 0)
            return NormalizedNetInterestIncome.Unchanged(facts);

        var tagById = lines.ToDictionary(line => line.Id, line => line.Tag);
        var history = await financialFactRepository
            .GetConsolidatedByIssuerIds(readIssuerIds, lines)
            .AsNoTracking()
            .Where(f => f.PeriodType == FactPeriodType.Duration)
            .ToListAsync(cancellationToken);

        var evidence = history.ConvertAll(f => (tagById[f.FinancialConceptId], f));
        return NormalizedNetInterestIncome.Read(facts, evidence, lineConceptIds, formFilter);
    }
}
