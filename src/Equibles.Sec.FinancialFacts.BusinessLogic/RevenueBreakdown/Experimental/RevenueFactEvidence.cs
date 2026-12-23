#nullable enable

using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// One reported fact for the experimental revenue breakdown API. <paramref name="InputId"/>
/// identifies the individual input within the caller's batch, independently of issuer, filing and
/// filing date. <paramref name="Concept"/> holds the taxonomy-qualified name independently of
/// any alias rank. <paramref name="Dimensions"/> preserves the raw axis and member pairs in
/// source order, including qualifiers. Null dimensions indicate unavailable context, while an
/// empty list indicates a known dimensionless context.
/// </summary>
/// <remarks>
/// Leave unavailable issuer, accession, document, concept and fiscal-period evidence null.
/// <paramref name="Unit"/> carries the original projection unit, including reporting currency.
/// <paramref name="PeriodStart"/> stays null when unavailable, and a zero
/// <paramref name="FiscalYear"/> carries the legacy unstamped value.
/// <paramref name="Decimals"/> is the reported XBRL decimals attribute.
/// Null means unknown and <see cref="int.MaxValue"/> represents INF, as on
/// <see cref="ParsedXbrlFact.Decimals"/>.
/// </remarks>
public sealed record RevenueFactEvidence(
    string InputId,
    string? IssuerId,
    string? Concept,
    RevenueBreakdownMeasure Measure,
    IReadOnlyList<ParsedXbrlDimension>? Dimensions,
    string? Unit,
    decimal Value,
    DateOnly PeriodEnd,
    DateOnly FiledDate,
    string? AccessionNumber = null,
    string? DocumentId = null,
    string? ConceptNamespace = null,
    DateOnly? PeriodStart = null,
    int FiscalYear = 0,
    SecFiscalPeriod? FiscalPeriod = null,
    int? Decimals = null
)
{
    internal ParsedXbrlDimension SelectDimension(int index)
    {
        var dimensions = Dimensions;
        if (dimensions is null)
            throw new InvalidOperationException(
                $"Fact '{InputId}' dimensions are unknown (selected index {index})."
            );

        var count = dimensions.Count;
        if (index < 0 || index >= count)
            throw new InvalidOperationException(
                $"Fact '{InputId}' dimension index {index} is out of range for {count} dimensions."
            );

        return dimensions[index]
            ?? throw new InvalidOperationException(
                $"Fact '{InputId}' dimension index {index} is null."
            );
    }
}
