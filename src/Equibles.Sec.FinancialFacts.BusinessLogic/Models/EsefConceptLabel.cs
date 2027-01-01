namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>A package concept and label, English when available. A presentation can request a specific label role.</summary>
public class EsefConceptLabel
{
    public string Namespace { get; init; }

    public string Name { get; init; }

    public string Label { get; init; }
}
