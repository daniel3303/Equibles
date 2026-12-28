using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;

/// <summary>
/// One annual figure an <see cref="IAnnualFinancialFactsReader"/> states. A figure read from somewhere other than one
/// tagged fact (summed, or recovered from a filing's statements) can name no concept and no filing: those members
/// stay null, and the tools leave their cells empty rather than fill them.
/// </summary>
public sealed record AnnualFact
{
    /// <summary>The fiscal year as stored on the issuer's facts (FinancialFact.FiscalYear), not its display name.</summary>
    public required int FiscalYear { get; init; }

    public required DateOnly PeriodStart { get; init; }

    public required DateOnly PeriodEnd { get; init; }

    /// <summary>The unit, e.g. <c>USD</c> or <c>EUR/shares</c>.</summary>
    public required string Unit { get; init; }

    /// <summary>
    /// The figure on its filing's share basis, before any split restatement; a sign or sum the host settled is already
    /// in it. The tools restate it from <see cref="ShareBasisDate"/>.
    /// </summary>
    public required decimal FiledValue { get; init; }

    /// <summary>
    /// When the filing stating the figure was filed: the Filed cell. Null when no one filing states it; the cell is
    /// then left empty, never filled with another date.
    /// </summary>
    public DateOnly? FiledDate { get; init; }

    /// <summary>
    /// The date whose share count <see cref="FiledValue"/> is stated on, which a split restatement starts from; read
    /// only for a figure a split moves. Null when the host cannot name it: such a figure is shown as filed and marked.
    /// </summary>
    public DateOnly? ShareBasisDate { get; init; }

    /// <summary>How a split moves the figure; a figure with no concept is still classified, by the host.</summary>
    public required FactSplitKind SplitKind { get; init; }

    /// <summary>
    /// False for a period no annual comparison reads (a transition period shorter than a year): the history and the
    /// statement still show it, a peer comparison never does.
    /// </summary>
    public bool IsComparable { get; init; } = true;

    /// <summary>The form of the filing stating the figure; null when no one filing states it.</summary>
    public DocumentType Form { get; init; }

    /// <summary>The accession of the filing stating the figure; null when no one filing states it.</summary>
    public string AccessionNumber { get; init; }

    /// <summary>
    /// The stored document stating the figure, offered as its source when the document is readable and of
    /// <see cref="Form"/>; null when there is none.
    /// </summary>
    public Guid? DocumentId { get; init; }

    /// <summary>The stored concept the figure was tagged under; null for a figure no one concept states.</summary>
    public Guid? FinancialConceptId { get; init; }

    public AnnualFactFlags Flags { get; init; }

    /// <summary>
    /// How the host calculated the figure; null for a reported one. It belongs to this figure alone:
    /// <see cref="InOwnReport"/> carries its own, and the stored fact this one replaces is not asked about.
    /// </summary>
    public FactCalculation Calculation { get; init; }

    /// <summary>
    /// The year as its own report states it, where this figure is a later annual report's (LaterReportRevenue): a
    /// statement and a revenue breakdown show it beside that report's other lines. Null for every other year.
    /// </summary>
    public AnnualFact InOwnReport { get; init; }
}
