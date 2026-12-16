using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>The comparison of one filing's stored text with its retained original.</summary>
public record FilingTableLossReport
{
    public FilingTableLossOutcome Outcome { get; init; }

    /// <summary>Tables with figures in the original.</summary>
    public int Tables { get; init; }

    /// <summary>Tables holding at least one finding.</summary>
    public int AffectedTables { get; init; }

    /// <summary>Figures lost or changed in sign, those of the headings apart.</summary>
    public int LostFigures { get; init; }

    /// <summary>Headings that lost a year, a month or how long the period is.</summary>
    public int LostPeriods { get; init; }

    /// <summary>Headings that lost only other words.</summary>
    public int LostHeadings { get; init; }

    /// <summary>Rows that lost their label or another entry in words.</summary>
    public int LostLabels { get; init; }

    /// <summary>Tables that lost the words giving their amounts' scale.</summary>
    public int LostScales { get; init; }

    /// <summary>
    /// Stored tables with rows the original does not hold. With <see cref="StoredOnlyFigures"/> and
    /// <see cref="StoredOnlyLines"/> this is the gate of a rebuild: when all three are zero, text made from the
    /// original holds every figure and word the stored text has. Above zero in any, the retained page is not the
    /// whole source of the stored text, and replacing the text from it would lose content.
    /// </summary>
    public int StoredOnlyTables { get; init; }

    /// <summary>Stored figures absent from the original, in tables that the original does hold.</summary>
    public int StoredOnlyFigures { get; init; }

    /// <summary>
    /// Other stored lines, prose or table, with words or figures the original does not hold. A document's title
    /// and the note on currency, which older converters added by themselves, are not counted.
    /// </summary>
    public int StoredOnlyLines { get; init; }

    /// <summary>Why nothing was compared, for <see cref="FilingTableLossOutcome.NotCompared"/>.</summary>
    public string Reason { get; init; }

    public IReadOnlyList<FilingTableLossFinding> Findings { get; init; } = [];
}
