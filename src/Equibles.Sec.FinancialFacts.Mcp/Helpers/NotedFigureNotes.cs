using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;

namespace Equibles.Sec.FinancialFacts.Mcp.Helpers;

/// <summary>
/// What an answer says under its table about the noted figures it shows (<see cref="NotedFigure"/>): each note once,
/// after the mark its rows carry and their names, and one line for the card. Both empty where it shows none.
/// </summary>
internal static class NotedFigureNotes
{
    /// <summary>The footnotes and the card line for the noted figures shown.</summary>
    /// <param name="rows">The noted rows, each with its printed name, in the table's order.</param>
    /// <param name="mark">What the table prints beside a noted figure.</param>
    public static (string Table, string Card) For(
        IEnumerable<(string Name, NotedFigure Figure)> rows,
        Func<NotedFigure, string> mark
    )
    {
        var printed = rows.ToList();
        return (
            string.Concat(
                printed
                    .GroupBy(row => (Mark: mark(row.Figure), row.Figure.Note))
                    .Select(group =>
                        $"\n_{group.Key.Mark} {string.Join(", ", group.Select(row => row.Name).Distinct())}: {group.Key.Note}_\n"
                    )
            ),
            // Figures that share a note can carry different short ones.
            string.Join(
                " ",
                printed.Select(row => row.Figure.CardNote ?? row.Figure.Note).Distinct()
            )
        );
    }
}
