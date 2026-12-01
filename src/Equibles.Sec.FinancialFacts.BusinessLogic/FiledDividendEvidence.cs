using Equibles.Core.Contracts;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads an issuer's facts of the last two years for a dividend on its common shares: a common or
/// ordinary share concept, a partnership's unit distribution, an IFRS total paid to the owners, or
/// the US total over every class when no preferred dividend is filed beside it, so a company that
/// pays only preferred dividends never counts.
/// </summary>
public class FiledDividendEvidence : IFiledDividendEvidence
{
    public const int YearsRead = 2;

    // Named for common or ordinary shares, or a partnership's units, in whichever class they state.
    private static readonly HashSet<(FactTaxonomy, string)> CommonShareConcepts =
    [
        (FactTaxonomy.UsGaap, "PaymentsOfDividendsCommonStock"),
        (FactTaxonomy.UsGaap, "CommonStockDividendsPerShareDeclared"),
        (FactTaxonomy.UsGaap, "CommonStockDividendsPerShareCashPaid"),
        (FactTaxonomy.UsGaap, "DividendsCommonStock"),
        (FactTaxonomy.UsGaap, "DividendsCommonStockCash"),
        (FactTaxonomy.UsGaap, "DistributionMadeToLimitedPartnerCashDistributionsPaid"),
        (FactTaxonomy.UsGaap, "DistributionMadeToLimitedPartnerDistributionsDeclaredPerUnit"),
        (FactTaxonomy.UsGaap, "DistributionMadeToLimitedPartnerDistributionsPaidPerUnit"),
        (FactTaxonomy.IfrsFull, "DividendsPaidOrdinaryShares"),
        (FactTaxonomy.IfrsFull, "DividendsPaidOrdinarySharesPerShare"),
        (FactTaxonomy.IfrsFull, "DividendsRecognisedAsDistributionsToOwnersPerShare"),
    ];

    // Totals paid to the entity's owners, read only undimensioned: a class member could be a preference share.
    private static readonly HashSet<(FactTaxonomy, string)> OwnerTotals =
    [
        (FactTaxonomy.IfrsFull, "DividendsPaid"),
        (FactTaxonomy.IfrsFull, "DividendsPaidClassifiedAsFinancingActivities"),
        (
            FactTaxonomy.IfrsFull,
            "DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities"
        ),
        (FactTaxonomy.IfrsFull, "DividendsRecognisedAsDistributionsToOwnersOfParent"),
    ];

    private static readonly (FactTaxonomy, string) AllClassesTotal = (
        FactTaxonomy.UsGaap,
        "PaymentsOfDividends"
    );

    private static readonly HashSet<(FactTaxonomy, string)> PreferredConcepts =
    [
        (FactTaxonomy.UsGaap, "PreferredStockDividendsIncomeStatementImpact"),
        (FactTaxonomy.UsGaap, "DividendsPreferredStock"),
        (FactTaxonomy.UsGaap, "DividendsPreferredStockCash"),
        (FactTaxonomy.UsGaap, "PaymentsOfDividendsPreferredStockAndPreferenceStock"),
        (FactTaxonomy.UsGaap, "PreferredStockDividendsPerShareDeclared"),
    ];

    private static readonly List<string> Tags = CommonShareConcepts
        .Concat(OwnerTotals)
        .Concat(PreferredConcepts)
        .Append(AllClassesTotal)
        .Select(concept => concept.Item2)
        .Distinct()
        .ToList();

    private readonly FinancialFactRepository _facts;

    public FiledDividendEvidence(FinancialFactRepository facts)
    {
        _facts = facts;
    }

    public async Task<FiledDividends> Read(
        Guid equityIssuerId,
        DateOnly today,
        CancellationToken cancellationToken = default
    )
    {
        var since = today.AddYears(-YearsRead);
        var recent = _facts.GetByIssuerId(equityIssuerId).Where(f => f.PeriodEnd >= since);
        if (!await recent.AnyAsync(cancellationToken))
            return FiledDividends.NoStatements;
        var filed = await recent
            .Where(f =>
                f.Value != 0
                && Tags.Contains(f.FinancialConcept.Tag)
                && (
                    f.FinancialConcept.Taxonomy == FactTaxonomy.UsGaap
                    || f.FinancialConcept.Taxonomy == FactTaxonomy.IfrsFull
                )
            )
            .Select(f => new
            {
                f.FinancialConcept.Taxonomy,
                f.FinancialConcept.Tag,
                Consolidated = f.DimensionsKey == "",
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        var concepts = filed.Select(fact => (fact.Taxonomy, fact.Tag)).ToHashSet();
        var consolidated = filed
            .Where(fact => fact.Consolidated)
            .Select(fact => (fact.Taxonomy, fact.Tag))
            .ToHashSet();
        var common =
            concepts.Overlaps(CommonShareConcepts)
            || consolidated.Overlaps(OwnerTotals)
            || consolidated.Contains(AllClassesTotal) && !concepts.Overlaps(PreferredConcepts);
        return common ? FiledDividends.CommonDividendsFiled : FiledDividends.NoneFiled;
    }
}
