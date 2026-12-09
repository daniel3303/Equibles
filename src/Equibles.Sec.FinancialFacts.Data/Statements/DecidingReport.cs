using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The report whose lines decide a period a sum reads (<see cref="ReportedParts"/>,
/// <see cref="ReportedDepreciationParts"/>): the newest that states it, unless that report stores no anchors and is a
/// copy of one that does. A report is stored twice when two sources file it, and only the copy with anchors shows
/// which lines are parts: Howden's FY2025 report is stored under its ESEF name and under a second accession filed the
/// same day.
/// </summary>
internal static class DecidingReport
{
    /// <summary>
    /// The newest fact of the deciding report among <paramref name="stated"/>, the facts that state one period. A
    /// report without anchors yields to the newest report with them only when it, and every report filed between them,
    /// states the very figures that report states (<paramref name="figures"/>), so a later report that restates the
    /// period still decides it.
    /// </summary>
    public static FinancialFact Of(
        IEnumerable<FinancialFact> stated,
        Func<Guid, bool> storesAnchors,
        IReadOnlyDictionary<Guid, HashSet<Figure>> figures
    )
    {
        var newestFirst = stated
            .OrderByDescending(f => f.FiledDate)
            .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
            .ToList();
        var newest = newestFirst[0];
        var anchored = newestFirst.FirstOrDefault(f => storesAnchors(f.DocumentId.Value));
        if (anchored == null || anchored.DocumentId == newest.DocumentId)
            return newest;
        var original = figures[anchored.DocumentId.Value];
        var isCopy = newestFirst
            .TakeWhile(f => f.DocumentId != anchored.DocumentId)
            .All(f => figures[f.DocumentId.Value].SetEquals(original));
        return isCopy ? anchored : newest;
    }

    /// <summary>Every figure each report states, for telling a copy from a restatement.</summary>
    public static Dictionary<Guid, HashSet<Figure>> FiguresOf(IEnumerable<FinancialFact> facts) =>
        facts
            .Where(f => f.DocumentId != null)
            .GroupBy(f => f.DocumentId.Value)
            .ToDictionary(report => report.Key, report => report.Select(Figure.Of).ToHashSet());

    /// <summary>One figure a report states.</summary>
    public readonly record struct Figure(
        Guid ConceptId,
        DateOnly Start,
        DateOnly End,
        string Unit,
        decimal Value
    )
    {
        public static Figure Of(FinancialFact fact) =>
            new(fact.FinancialConceptId, fact.PeriodStart, fact.PeriodEnd, fact.Unit, fact.Value);
    }
}
