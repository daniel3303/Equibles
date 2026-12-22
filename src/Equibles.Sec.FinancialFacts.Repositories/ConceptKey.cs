using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>What a reader of facts needs from a stored concept: its id and the pair it is unique by.</summary>
public sealed record ConceptKey(Guid Id, FactTaxonomy Taxonomy, string Tag);
