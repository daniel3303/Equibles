namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>One difference, with what an auditor needs to find it in the original.</summary>
public record FilingTableLossFinding
{
    public FilingTableLossKind Kind { get; init; }

    /// <summary>The submission document holding the table, such as "EX-99.1".</summary>
    public string Exhibit { get; init; }

    /// <summary>Position of the table among that document's tables, from 1.</summary>
    public int Table { get; init; }

    public string TableHeading { get; init; }

    /// <summary>Label of the row, or null when the finding is about the whole table.</summary>
    public string Row { get; init; }

    /// <summary>
    /// Positions, from 1, of the lost figures among the figures of the original's row; the same position
    /// on many rows is a lost column.
    /// </summary>
    public IReadOnlyList<int> Positions { get; init; } = [];

    /// <summary>The figures or words lost, as the original gives them.</summary>
    public IReadOnlyList<string> Lost { get; init; } = [];
}
