namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// What an ESEF report package says about the filer's own concepts: their labels, and the ESMA anchors that
/// place each one beside the IFRS concepts it is wider or narrower than, and the summation arcs of its calculation
/// linkbase.
/// </summary>
public class EsefExtensionTaxonomy
{
    public List<EsefConceptLabel> Labels { get; init; } = [];

    public List<EsefConceptAnchor> Anchors { get; init; } = [];

    public List<EsefCalculationArc> Calculations { get; init; } = [];
}
