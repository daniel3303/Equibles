namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>One Markdown table with the prose lines just above it.</summary>
internal sealed class FilingTextTable
{
    public string Exhibit { get; init; }

    /// <summary>Position among the tables of the same submission document, from 1.</summary>
    public int Position { get; init; }

    public IReadOnlyList<string> Above { get; init; } = [];

    public List<FilingTextRow> Rows { get; } = [];

    public int FigureCount => Rows.Sum(row => row.Figures.Count);
}
