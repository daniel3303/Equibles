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

    /// <summary>Figures lost from the tables' rows, those of their headings apart.</summary>
    public int LostFigures { get; init; }

    /// <summary>Heading rows that lost a period, a year or other words.</summary>
    public int LostHeadings { get; init; }

    /// <summary>
    /// Stored tables with figures that the original does not hold. Above zero, the retained original is not the
    /// whole source of the stored text, so replacing the text from it would lose content.
    /// </summary>
    public int StoredOnlyTables { get; init; }

    public IReadOnlyList<FilingTableLossFinding> Findings { get; init; } = [];
}
