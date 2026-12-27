using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Mcp.Helpers;

/// <summary>
/// What an answer says under its table about the calculated figures it shows (<see cref="FactCalculation"/>): each
/// note once, after the mark its rows carry, and one line for the card. Both empty where no figure was calculated.
/// </summary>
internal static class CalculationNotes
{
    /// <summary>The footnotes and the card line for the calculated figures among the rows.</summary>
    /// <param name="rows">The rows shown, each with its printed name and whether it is a worked-out period.</param>
    /// <param name="calculations">The calculations behind the rows.</param>
    /// <param name="mark">What the table prints beside a calculated figure.</param>
    /// <param name="namesRows">
    /// Whether every note names its rows; a long history names them only where one mark stands for several notes.
    /// </param>
    public static (string Table, string Card) For(
        IEnumerable<(string Name, FinancialFact Fact, bool WorkedOut)> rows,
        FactCalculations calculations,
        Func<FactCalculation, string> mark,
        bool namesRows
    )
    {
        var noted = rows.SelectMany(row =>
                calculations
                    .Behind(row.Fact)
                    .Select(calculation => (row.Name, row.WorkedOut, Calculation: calculation))
            )
            .GroupBy(row =>
                (
                    row.WorkedOut,
                    Mark: row.WorkedOut ? null : mark(row.Calculation),
                    row.Calculation.Note
                )
            )
            .OrderBy(group => group.Key.WorkedOut)
            .ToList();
        var table = noted.Select(group =>
        {
            var names = string.Join(", ", group.Select(row => row.Name).Distinct());
            // A worked-out period keeps its own mark, so only its name ties it to the note.
            if (group.Key.WorkedOut)
                return $"\n_{names}: worked out from figures of which at least one is calculated. {group.Key.Note}_\n";
            var named =
                namesRows
                || noted.Count(other => !other.Key.WorkedOut && other.Key.Mark == group.Key.Mark)
                    > 1;
            return $"\n_{group.Key.Mark}{(named ? " " + names : "")}: {group.Key.Note}_\n";
        });
        var card = noted
            .Select(group => group.First().Calculation)
            .Select(calculation => calculation.CardNote ?? calculation.Note)
            .Distinct();
        return (string.Concat(table), string.Join(" ", card));
    }
}
