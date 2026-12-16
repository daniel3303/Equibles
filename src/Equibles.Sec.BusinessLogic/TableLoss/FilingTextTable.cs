namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>One Markdown table with the prose lines between it and the table before.</summary>
internal sealed class FilingTextTable
{
    public string Exhibit { get; init; }

    /// <summary>Position among the tables of the same submission document, from 1.</summary>
    public int Position { get; init; }

    public IReadOnlyList<FilingTextRow> Above { get; init; } = [];

    public List<FilingTextRow> Rows { get; } = [];

    /// <summary>How many rows stand before the first labelled amount and so name the columns.</summary>
    public int HeadingRows
    {
        get
        {
            var rows = Rows.TakeWhile(row => !row.StatesAmount).Count();
            return rows == Rows.Count ? 0 : rows;
        }
    }
}
