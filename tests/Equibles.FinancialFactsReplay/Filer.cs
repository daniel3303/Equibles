using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.FinancialFactsReplay;

/// <summary>One filer's facts as the importer hands them to the quality filter.</summary>
public sealed record Filer(
    string Entry,
    long Cik,
    string Name,
    List<FinancialFact> Facts,
    Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid> ConceptIds,
    Dictionary<Guid, string> ConceptNames
);
