using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;

/// <summary>
/// A figure a filing states that a host does not hold as a fact, because something about it is not confirmed. The
/// statement and fact tools show it, marked and with the host's note, only where they show nothing else for its
/// period. It is for reading: nothing is worked out from it, compared with it or ranked by it.
/// </summary>
public sealed record NotedFigure
{
    public const string DefaultBasis = "Not confirmed";
    public const string DefaultMarker = "(not confirmed)";

    /// <summary>How many days apart the figures of one <see cref="PeriodGroup"/> may start, and may end.</summary>
    public const int MaxPeriodGroupDays = 7;

    /// <summary>The concept the filing states it under, one of those the source was asked for.</summary>
    public required FinancialConceptAliases.ConceptRef Concept { get; init; }

    /// <summary>The first day covered; for a balance its own date, the same as <see cref="PeriodEnd"/>.</summary>
    public required DateOnly PeriodStart { get; init; }

    public required DateOnly PeriodEnd { get; init; }

    /// <summary>The fiscal year as facts store it, the calendar year it ends in.</summary>
    public required int FiscalYear { get; init; }

    /// <summary>
    /// The period it is shown for, whose length the dates must have: a half-year is <see cref="SecFiscalPeriod.H1"/>
    /// or <see cref="SecFiscalPeriod.H2"/>, and a running total (six months of a company with quarters) has none. A
    /// figure whose dates do not fit it is left out with a logged warning, since its cell cannot be known.
    /// </summary>
    public required SecFiscalPeriod FiscalPeriod { get; init; }

    /// <summary>
    /// The host's proof that filings date one flow period slightly apart (30 and 31 December): figures of one fiscal
    /// year and period that carry the same key are that one period, and the tools choose among them by filing, not by
    /// the later end. Each keeps its own dates, which the tools print. Null, the default, joins nothing. A key on a
    /// balance is ignored, and one whose figures lie more than <see cref="MaxPeriodGroupDays"/> days apart is refused
    /// with a logged warning, which leaves them as they are without it. A key proves nothing of another fiscal label's
    /// period. One filing has one amount for a concept, a label and its dates: of two different ones for dates a group
    /// holds neither is shown, with a logged warning, since nothing tells which is the filing's.
    /// </summary>
    public string PeriodGroup
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>The figure as the host wants it read: printed unchanged unless <see cref="ShareBasisDate"/> is set.</summary>
    public required decimal Value { get; init; }

    /// <summary>
    /// The date whose share count a per-share figure or a share count is stated on, its filing's date for one taken
    /// from there as it stands. The tools then restate it for the splits after that date, as they do the rows beside
    /// it. Null, the default, leaves <see cref="Value"/> alone: the tools cannot know a split is not in it already.
    /// </summary>
    public DateOnly? ShareBasisDate { get; init; }

    public required string Unit { get; init; }

    /// <summary>The form of the filing it comes from.</summary>
    public required DocumentType Form { get; init; }

    public required DateOnly FiledDate { get; init; }

    public required string AccessionNumber { get; init; }

    /// <summary>The stored filing, when the host has it.</summary>
    public Guid? DocumentId { get; init; }

    /// <summary>What is not confirmed, for the reader of the answer. A figure cannot be shown without it.</summary>
    public required string Note
    {
        get;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value, nameof(Note));
            field = value;
        }
    }

    /// <summary>A shorter note for the answer's card; null shows <see cref="Note"/>.</summary>
    public string CardNote { get; init; }

    /// <summary>What a statement's Basis column reads.</summary>
    public string Basis
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? DefaultBasis : value;
    } = DefaultBasis;

    /// <summary>The mark beside the value in a history.</summary>
    public string Marker
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? DefaultMarker : value;
    } = DefaultMarker;
}
