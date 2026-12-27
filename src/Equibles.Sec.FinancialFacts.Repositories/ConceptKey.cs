using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// What a reader of facts needs from a stored concept: its id and the pair it is unique by, taken together from the stored
/// row, as <see cref="FinancialConceptRepository"/> does. A read of named lines selects by the id and decides by the pair
/// which checks can concern it, so a pair that is not the id's own would show a withheld figure.
/// </summary>
public sealed record ConceptKey
{
    internal ConceptKey(Guid id, FactTaxonomy taxonomy, string tag)
    {
        Id = id;
        Taxonomy = taxonomy;
        Tag = tag;
    }

    public Guid Id { get; }

    public FactTaxonomy Taxonomy { get; }

    public string Tag { get; }
}
