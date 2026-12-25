using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>A stored concept's key with what a page shows for it.</summary>
public sealed record DescribedConcept
{
    internal DescribedConcept(
        ConceptKey key,
        string label,
        string description,
        ConceptBalance? balance
    )
    {
        Key = key;
        Label = label;
        Description = description;
        Balance = balance;
    }

    public ConceptKey Key { get; }

    public string Label { get; }

    public string Description { get; }

    public ConceptBalance? Balance { get; }
}
