using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>One balance sheet total one filing states for one date, the evidence <see cref="SingleFilingSheets"/> judges.</summary>
public sealed record StatedSheetTotal(
    Guid IssuerId,
    FactTaxonomy Taxonomy,
    string Tag,
    DateOnly Date,
    string Unit,
    decimal Value,
    DocumentType Form,
    DateOnly FiledDate,
    string AccessionNumber
);
