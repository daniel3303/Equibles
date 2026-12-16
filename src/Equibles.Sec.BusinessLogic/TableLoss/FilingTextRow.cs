namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>One row of a Markdown table, reduced to what formatting cannot change.</summary>
internal sealed class FilingTextRow
{
    public FilingTextRow(IReadOnlyList<string> cells)
    {
        Cells = cells.Where(cell => cell.Length > 0).ToList();
        Figures = FilingFigure.Read(Cells);
        Key = FilingTextTables.Key(string.Concat(Cells));
        Label = Cells.FirstOrDefault(cell => cell.Any(char.IsLetter));
        LabelKey = FilingTextTables.Key(Label);
    }

    public IReadOnlyList<string> Cells { get; }

    public IReadOnlyList<FilingFigure> Figures { get; }

    /// <summary>Every letter and digit of the row, in order.</summary>
    public string Key { get; }

    public string Label { get; }

    public string LabelKey { get; }
}
