using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// An immutable filing observation. Supply only consolidated or single common-class contexts
/// mapped to a listing. Keep the original dimensions key. ReportingUnit identifies the
/// underlying security unit (e.g. ordinary share or receipt), independently of currency.
/// </summary>
public sealed record SplitBasisFact(
    Guid IssuerId,
    Guid ListingId,
    string ReportingUnit,
    Guid ConceptId,
    FactTaxonomy Taxonomy,
    string Tag,
    string Unit,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string AccessionNumber,
    string DimensionsKey,
    DateOnly FiledDate,
    decimal Value,
    int? Decimals,
    EpsStatement Statement = null
)
{
    public static SplitBasisFact From(
        FinancialFact fact,
        Guid listingId,
        string reportingUnit,
        FactTaxonomy taxonomy,
        string tag,
        EpsStatement statement = null
    )
    {
        if (fact.PeriodType != FactPeriodType.Duration || fact.WorkedOutFrom != null)
            throw new ArgumentException(
                "Only filed duration facts have a comparative basis.",
                nameof(fact)
            );
        return new(
            fact.EquityIssuerId,
            listingId,
            reportingUnit,
            fact.FinancialConceptId,
            taxonomy,
            tag,
            fact.Unit,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.AccessionNumber,
            fact.DimensionsKey,
            fact.FiledDate,
            fact.Value,
            fact.Decimals,
            statement
        );
    }

    internal bool IsEps =>
        PerShareScale.IsMoneyPerShare(Unit) && (Matches("eps-basic") || Matches("eps-diluted"));
    internal bool IsCount =>
        Unit == "shares"
        && (Matches("weighted-average-shares-basic") || Matches("weighted-average-shares-diluted"));

    internal bool SharesMeasureWith(SplitBasisFact eps)
    {
        if (Taxonomy != eps.Taxonomy || Unit != eps.Unit || !IsEps)
            return false;
        return Matches("eps-basic") && eps.Matches("eps-basic")
            || Matches("eps-diluted") && eps.Matches("eps-diluted");
    }

    internal bool AppliesTo(SplitBasisFact eps)
    {
        if (Taxonomy != eps.Taxonomy)
            return false;
        var basic = eps.Matches("eps-basic");
        var diluted = eps.Matches("eps-diluted");
        if (IsCount)
            return basic && Matches("weighted-average-shares-basic")
                || diluted && Matches("weighted-average-shares-diluted");
        if (Unit != eps.Unit[..3])
            return false;
        return (Taxonomy, Tag) switch
        {
            (FactTaxonomy.UsGaap, "NetIncomeLossAvailableToCommonStockholdersBasic")
            or (
                FactTaxonomy.IfrsFull,
                "ProfitLossAttributableToOrdinaryEquityHoldersOfParentEntity"
            ) => basic,
            (FactTaxonomy.UsGaap, "NetIncomeLossAvailableToCommonStockholdersDiluted")
            or (
                FactTaxonomy.IfrsFull,
                "ProfitLossAttributableToOrdinaryEquityHoldersOfParentEntityIncludingDilutiveEffects"
            ) => diluted,
            _ => false,
        };
    }

    private bool Matches(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts)
        && concepts.Any(c => c.Taxonomy == Taxonomy && c.Tag == Tag);
}
