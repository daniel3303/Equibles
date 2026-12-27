using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One line of a financial statement: the ordered XBRL concept variants that
/// express it (<see cref="Concepts"/>, resolved from an alias in
/// <see cref="FinancialConceptAliases"/>) and the human-readable
/// <see cref="Label"/> to render for it. Consumers pick the first variant a
/// company reported for the requested period — earlier concepts are the
/// broader/preferred measure, later ones only fill gaps (a tag transition or a
/// narrower variant like ADBE's software-specific R&amp;D tag). Ordering within
/// a statement is the order these are declared in
/// <see cref="FinancialStatementConcepts"/>.
/// </summary>
public class StatementLine
{
    public StatementLine(
        string alias,
        string label,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts
    )
    {
        Alias = alias;
        Label = label;
        Concepts = concepts;
    }

    /// <summary>The <see cref="FinancialConceptAliases"/> key the line resolves through.</summary>
    public string Alias { get; }

    public string Label { get; }

    /// <summary>
    /// What the filing itself calls the concept shown, set only where <see cref="Label"/> would misstate its scope.
    /// Read it through <see cref="EsefLineLabels"/>, which knows the concept behind the fact on screen.
    /// </summary>
    public string FiledLabel { get; init; }

    /// <summary>
    /// True for a line whose figure the filer gives outside the statement itself
    /// (<see cref="OffStatementFigures"/>): it is listed after the statement's own lines and never adds to them.
    /// </summary>
    public bool IsOffStatement { get; init; }

    /// <summary>Ordered tag variants; the first is the preferred concept.</summary>
    public IReadOnlyList<FinancialConceptAliases.ConceptRef> Concepts { get; }

    /// <summary>The preferred concept's taxonomy (first variant).</summary>
    public FactTaxonomy Taxonomy => Concepts[0].Taxonomy;

    /// <summary>The preferred concept's tag (first variant).</summary>
    public string Tag => Concepts[0].Tag;
}
