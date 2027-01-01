namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// What an ESEF report package says about the filer's own concepts: their labels, and the ESMA anchors that
/// place each one beside the IFRS concepts it is wider or narrower than, and the summation arcs of its calculation
/// linkbase. The profit or loss presentation also includes IFRS concepts.
/// </summary>
public class EsefExtensionTaxonomy
{
    public List<EsefConceptLabel> Labels { get; init; } = [];

    /// <summary>Profit or loss presentation in filing order. IFRS concepts have no namespace.</summary>
    public List<EsefConceptLabel> IncomeLines { get; init; } = [];

    public List<EsefConceptAnchor> Anchors { get; init; } = [];

    public List<EsefCalculationArc> Calculations { get; init; } = [];
}
