using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The lines a filer states on a statement's face that the fixed template has no place for: a
/// cost only its industry reports, a concept from its own taxonomy. Which rows, their labels and
/// their order are read off the filer's own as-reported statement; every value still comes from
/// its facts, so a statement's parts add up to the totals it shows.
/// </summary>
public static class FilerStatementLines
{
    /// <summary>Prefix of a filer line's <see cref="StatementLine.Alias"/>, followed by its taxonomy and tag.</summary>
    public const string AliasPrefix = "reported:";

    public static bool IsFilerLine(StatementLine line) =>
        line.Alias.StartsWith(AliasPrefix, StringComparison.Ordinal);

    /// <summary>The as-reported statement kind that holds a statement type's face, null when none does.</summary>
    public static ReportedStatementKind? KindOf(FinancialStatementType type) =>
        type switch
        {
            FinancialStatementType.IncomeStatement => ReportedStatementKind.Income,
            FinancialStatementType.BalanceSheet => ReportedStatementKind.BalanceSheet,
            FinancialStatementType.CashFlow => ReportedStatementKind.CashFlow,
            _ => null,
        };

    /// <summary>
    /// <paramref name="lines"/> with the statement's face rows that none of them covers, each
    /// placed after the line its filer states it under. A row counts only on the statement's
    /// primary basis: a row under a presentation member (a share class, a segment) has no
    /// consolidated fact to read.
    /// </summary>
    public static IReadOnlyList<StatementLine> Merge(
        IReadOnlyList<StatementLine> lines,
        ReportedStatementPayload statement
    )
    {
        var lineByConcept = new Dictionary<(FactTaxonomy Taxonomy, string Tag), int>();
        for (var index = 0; index < lines.Count; index++)
        {
            foreach (var concept in lines[index].Concepts)
            {
                lineByConcept.TryAdd((concept.Taxonomy, concept.Tag), index);
            }
        }

        var rows = (statement?.Rows ?? [])
            .Where(row =>
                !row.IsAbstract
                && row.PresentationContext == null
                && row.Values.Any(value => value != null)
            )
            .Select(row => (Row: row, Concept: ConceptOf(row)))
            .Where(row => row.Concept != null)
            .DistinctBy(row => (row.Concept.Taxonomy, row.Concept.Tag))
            .Select(row =>
                (
                    row.Row,
                    row.Concept,
                    Line: lineByConcept.TryGetValue(
                        (row.Concept.Taxonomy, row.Concept.Tag),
                        out var index
                    )
                        ? index
                        : (int?)null
                )
            )
            .ToList();
        if (rows.All(row => row.Line != null))
            return lines;

        // A filer orders its statement its own way (interest inside operating expenses), so only
        // the rows that keep the template's order say where the rows between them belong.
        var anchors = LongestRisingRun(rows.Select(row => row.Line).ToList());
        var before = new Dictionary<int, List<StatementLine>>();
        var after = new Dictionary<int, List<StatementLine>>();
        var unplaced = new List<StatementLine>();
        int? anchor = null;
        for (var position = 0; position < rows.Count; position++)
        {
            var (row, concept, line) = rows[position];
            if (line != null)
            {
                if (anchors.Contains(position))
                {
                    if (anchor == null && unplaced.Count > 0)
                    {
                        before[line.Value] = unplaced;
                        unplaced = [];
                    }
                    anchor = line;
                }
                continue;
            }

            var filerLine = new StatementLine(
                $"{AliasPrefix}{concept.Taxonomy}:{concept.Tag}",
                string.IsNullOrWhiteSpace(row.Label) ? concept.Tag : row.Label.Trim(),
                [concept]
            );
            if (anchor == null)
            {
                unplaced.Add(filerLine);
            }
            else if (after.TryGetValue(anchor.Value, out var placed))
            {
                placed.Add(filerLine);
            }
            else
            {
                after[anchor.Value] = [filerLine];
            }
        }

        var merged = new List<StatementLine>(lines.Count + rows.Count);
        for (var index = 0; index < lines.Count; index++)
        {
            if (before.TryGetValue(index, out var leading))
                merged.AddRange(leading);
            merged.Add(lines[index]);
            if (after.TryGetValue(index, out var trailing))
                merged.AddRange(trailing);
        }
        // A statement sharing no line with the template gives its rows no place among them.
        merged.AddRange(unplaced);
        return merged;
    }

    /// <summary>
    /// One fact per filer-line concept for the exact period the statement's own lines show. A
    /// companion on another span, or under a dimension, is another figure and never fills a line,
    /// and neither does a money figure one of the statement's own lines already shows (a filer's
    /// "attributable to common stockholders" row beside net income).
    /// </summary>
    public static Dictionary<Guid, FinancialFact> PickFacts(
        IEnumerable<FinancialFact> candidates,
        IReadOnlyCollection<FinancialFact> statementFacts,
        SecFiscalPeriod fiscalPeriod,
        // The units of the candidates as filed, where the caller has replaced figures since.
        SeriesUnits units = null
    )
    {
        if (StatementSpan(statementFacts) is not { } span)
            return [];

        var ofSpan = candidates
            .Where(fact =>
                string.IsNullOrEmpty(fact.DimensionsKey)
                && fact.PeriodStart == span.Start
                && fact.PeriodEnd == span.End
            )
            .ToList();

        var shown = statementFacts
            .Where(fact => fact.PeriodStart == span.Start && fact.PeriodEnd == span.End)
            .Select(fact => (fact.Unit, fact.Value))
            .ToHashSet();
        return StatementLineFacts
            .PickCurrentlyReportedByConcept(ofSpan, fiscalPeriod, units ?? new SeriesUnits(ofSpan))
            .Where(picked => !RepeatsAShownFigure(picked.Value, shown))
            .ToDictionary(picked => picked.Key, picked => picked.Value);
    }

    private static bool RepeatsAShownFigure(
        FinancialFact fact,
        HashSet<(string Unit, decimal Value)> shown
    ) => RepeatsAShownFigure(fact.Unit, fact.Value, shown);

    /// <summary>
    /// True when a filer line's figure repeats one of <paramref name="shown"/>, the figures the statement's own lines
    /// show for the same exact period, so the line leaves that period empty. Zero and per-share or count figures
    /// coincide between unrelated lines; an equal non-zero amount of money on one exact period is the same figure
    /// under a second concept.
    /// </summary>
    public static bool RepeatsAShownFigure(
        string unit,
        decimal value,
        IReadOnlySet<(string Unit, decimal Value)> shown
    ) => value != 0 && CurrencyUnits.IsCurrency(unit) && shown.Contains((unit, value));

    /// <summary>The period most of a statement's lines show, null for a statement with no line.</summary>
    public static (DateOnly Start, DateOnly End)? StatementSpan(
        IReadOnlyCollection<FinancialFact> statementFacts
    ) =>
        statementFacts.Count == 0
            ? null
            : statementFacts
                .GroupBy(fact => (Start: fact.PeriodStart, End: fact.PeriodEnd))
                .OrderByDescending(group => group.Count())
                .ThenByDescending(group => group.Key.End)
                .ThenBy(group => group.Key.Start)
                .First()
                .Key;

    // A concept from the filer's own taxonomy is stored under its lowercased prefix
    // (XbrlFactExtractionService.TryResolveConcept); a prefix naming no stored concept matches no
    // fact, so its line is simply never shown.
    internal static FinancialConceptAliases.ConceptRef ConceptOf(ReportedStatementRow row)
    {
        if (string.IsNullOrWhiteSpace(row.Taxonomy) || string.IsNullOrWhiteSpace(row.Concept))
            return null;

        var prefix = row.Taxonomy.Trim().ToLowerInvariant();
        var tag = row.Concept.Trim();
        return prefix switch
        {
            "us-gaap" => new(FactTaxonomy.UsGaap, tag),
            "ifrs-full" => new(FactTaxonomy.IfrsFull, tag),
            "dei" => new(FactTaxonomy.Dei, tag),
            "srt" => new(FactTaxonomy.Srt, tag),
            "invest" => new(FactTaxonomy.Invest, tag),
            _ => new(FactTaxonomy.Custom, $"{prefix}:{tag}"),
        };
    }

    // Positions of the longest run of rows whose template lines strictly rise; rows covered by
    // no line (null) take no part.
    private static HashSet<int> LongestRisingRun(IReadOnlyList<int?> lineByPosition)
    {
        var length = new int[lineByPosition.Count];
        var previous = new int[lineByPosition.Count];
        var best = -1;
        for (var position = 0; position < lineByPosition.Count; position++)
        {
            previous[position] = -1;
            if (lineByPosition[position] is not { } line)
                continue;

            length[position] = 1;
            for (var earlier = 0; earlier < position; earlier++)
            {
                if (
                    lineByPosition[earlier] is { } earlierLine
                    && earlierLine < line
                    && length[earlier] + 1 > length[position]
                )
                {
                    length[position] = length[earlier] + 1;
                    previous[position] = earlier;
                }
            }
            if (best < 0 || length[position] > length[best])
                best = position;
        }

        var run = new HashSet<int>();
        for (var position = best; position >= 0; position = previous[position])
        {
            run.Add(position);
        }
        return run;
    }
}
