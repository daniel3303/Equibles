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
        var noted = rows.GroupBy(row => (Mark: mark(row.Figure), row.Figure.Note)).ToList();
        return (
            string.Concat(
                noted.Select(group =>
                    $"\n_{group.Key.Mark} {string.Join(", ", group.Select(row => row.Name).Distinct())}: {group.Key.Note}_\n"
                )
            ),
            string.Join(
                " ",
                noted
                    .Select(group => group.First().Figure)
                    .Select(figure => figure.CardNote ?? figure.Note)
                    .Distinct()
            )
        );
    }
}
