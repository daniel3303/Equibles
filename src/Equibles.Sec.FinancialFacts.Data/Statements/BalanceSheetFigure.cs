using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One consolidated balance as a filing states it, the shape <see cref="BalanceSheetEvaluator"/> judges. A stored
/// fact and a served figure both map to it, so ingestion and a served-data check apply the same rules.
/// </summary>
public sealed record BalanceSheetFigure(
    FactTaxonomy Taxonomy,
    string Tag,
    string Unit,
    DateOnly Date,
    string Accession,
    DocumentType Form,
    DateOnly Filed,
    FinancialFactSource Source,
    decimal Value
)
{
    /// <summary>The figure of a consolidated instant fact, or null for any other fact.</summary>
    public static BalanceSheetFigure From(FinancialFact fact, FactTaxonomy taxonomy, string tag) =>
        fact.PeriodType == FactPeriodType.Instant && fact.DimensionsKey == string.Empty
            ? new BalanceSheetFigure(
                taxonomy,
                tag,
                fact.Unit,
                fact.PeriodEnd,
                fact.AccessionNumber,
                fact.Form,
                fact.FiledDate,
                fact.Source,
                fact.Value
            )
            : null;
}
