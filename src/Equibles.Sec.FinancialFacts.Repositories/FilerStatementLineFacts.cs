using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// A statement's lines with the filer's own face lines (<see cref="FilerStatementLines"/>) and
/// the facts that fill them. One loader for the statement tool and a host's own readers, so a
/// statement shows the same lines on every surface.
/// </summary>
public static class FilerStatementLineFacts
{
    /// <summary>
    /// The statement's lines, filer lines included and the lines given outside it last
    /// (<see cref="OffStatementFigures"/>), with one fact per concept of those two kinds.
    /// </summary>
    public sealed record Statement(
        IReadOnlyList<StatementLine> Lines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> ConceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> Facts
    );

    /// <summary>
    /// <paramref name="lines"/> with the filer's own lines for a statement read across periods: the
    /// rows of its newest statement and of its newest annual report's, which between them state
    /// the face the filer presents now for a quarter and for a year.
    /// </summary>
    public static async Task<IReadOnlyList<StatementLine>> ForHistory(
        ReportedFinancialStatementRepository reportedStatementRepository,
        Guid issuerId,
        FinancialStatementType statementType,
        IReadOnlyList<StatementLine> lines,
        CancellationToken cancellationToken = default
    )
    {
        if (FilerStatementLines.KindOf(statementType) is not { } kind)
            return lines;

        var faces = (
            await reportedStatementRepository
                .GetOfTheCompany()
                .Where(statement =>
                    statement.EquityIssuerId == issuerId
                    && statement.Kind == kind
                    && !statement.IsParenthetical
                )
                .Select(statement => new
                {
                    statement.Id,
                    statement.Form,
                    statement.FiledDate,
                    statement.Position,
                })
                .ToListAsync(cancellationToken)
        ).OrderByDescending(statement => statement.FiledDate).ThenBy(statement => statement.Position).ToList();
        var newest = new[]
        {
            faces.FirstOrDefault(),
            faces.FirstOrDefault(statement =>
                FinancialFactSourcePriority.IsAnnualPeriodicForm(statement.Form)
            ),
        }
            .Where(statement => statement != null)
            .Select(statement => statement.Id)
            .Distinct()
            .ToList();
        if (newest.Count == 0)
            return lines;

        var payloads = await reportedStatementRepository
            .GetAll()
            .Where(statement => newest.Contains(statement.Id))
            .Select(statement => new { statement.Id, statement.Payload })
            .ToListAsync(cancellationToken);
        return newest
            .Select(id => payloads.First(statement => statement.Id == id).Payload)
            .Where(payload => !string.IsNullOrEmpty(payload))
            .Aggregate(
                lines,
                (merged, payload) =>
                    FilerStatementLines.Merge(
                        merged,
                        JsonSerializer.Deserialize<ReportedStatementPayload>(payload)
                    )
            );
    }

    /// <summary>
    /// Reads the filer's as-reported statement for the exact period <paramref name="statementFacts"/>
    /// show, loads the consolidated facts of the rows no line covers, and moves out the lines that
    /// statement proves are given outside it. Returns null when it has neither, so the caller keeps
    /// its statement unchanged.
    /// </summary>
    /// <param name="knownFacts">The fact repository, already limited to what was known on a day when the caller reads one.</param>
    /// <param name="knownOn">That day, so a statement filed after it names no line.</param>
    public static async Task<Statement> ForStatement(
        FinancialFactRepository knownFacts,
        FinancialConceptRepository financialConceptRepository,
        ReportedFinancialStatementRepository reportedStatementRepository,
        Guid issuerId,
        FinancialStatementType statementType,
        SecFiscalPeriod fiscalPeriod,
        IReadOnlyList<StatementLine> lines,
        IReadOnlyCollection<FinancialFact> statementFacts,
        DateOnly? knownOn = null,
        CancellationToken cancellationToken = default
    )
    {
        if (
            FilerStatementLines.KindOf(statementType) is not { } kind
            || FilerStatementLines.StatementSpan(statementFacts) is not { } span
        )
            return null;

        var payload = await reportedStatementRepository
            .GetPrimaryByPeriodEnd(issuerId, kind, span.End, knownOn)
            .Select(statement => statement.Payload)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrEmpty(payload))
            return
                statementType == FinancialStatementType.IncomeStatement
                && fiscalPeriod == SecFiscalPeriod.FullYear
                ? await EsefIncomeLineFacts.Read(
                    knownFacts,
                    financialConceptRepository,
                    issuerId,
                    lines,
                    statementFacts,
                    span,
                    knownOn,
                    cancellationToken
                )
                : null;

        var reported = JsonSerializer.Deserialize<ReportedStatementPayload>(payload);
        var merged = FilerStatementLines.Merge(lines, reported);
        var filerLines = merged.Where(FilerStatementLines.IsFilerLine).ToList();
        var readLines =
            statementType == FinancialStatementType.IncomeStatement
                ? lines.Where(OffStatementFigures.IsRead).ToList()
                : [];
        if (filerLines.Count == 0 && readLines.Count == 0)
            return null;

        var conceptIdByKey = await ConceptIds(
            financialConceptRepository,
            [.. filerLines, .. readLines],
            cancellationToken
        );
        var offStatement = await OffStatement(
            knownFacts,
            issuerId,
            reported,
            span,
            lines,
            readLines,
            conceptIdByKey,
            statementFacts,
            cancellationToken
        );
        var filerFacts = await FilerFacts(
            knownFacts,
            financialConceptRepository,
            issuerId,
            // A dated statement keeps every line as it stood that day.
            statementType == FinancialStatementType.BalanceSheet
                && knownOn == null,
            fiscalPeriod,
            filerLines,
            conceptIdByKey,
            statementFacts,
            span,
            cancellationToken
        );
        if (filerFacts.Count == 0 && offStatement.Count == 0)
            return null;

        var shown = OffStatementFigures.MoveOut(
            filerFacts.Count == 0 ? lines : merged,
            offStatement.Keys.ToHashSet()
        );
        var facts = new Dictionary<Guid, FinancialFact>(filerFacts);
        foreach (var fact in offStatement.Values)
            facts.TryAdd(fact.FinancialConceptId, fact);
        return new Statement(
            shown,
            conceptIdByKey
                .Where(concept => facts.ContainsKey(concept.Value))
                .ToDictionary(concept => concept.Key, concept => concept.Value),
            facts
        );
    }

    /// <summary>
    /// The periods whose figure the filer's own statements prove is given outside the statement
    /// (<see cref="OffStatementFigures"/>), by line alias, for a reader of many periods at once. A
    /// fourth quarter subtracted from its year is no fact, so it follows its year.
    /// </summary>
    /// <param name="facts">The issuer's consolidated facts of <paramref name="lines"/>.</param>
    public static async Task<
        IReadOnlyDictionary<string, IReadOnlySet<(DateOnly Start, DateOnly End)>>
    > OffStatementPeriods(
        ReportedFinancialStatementRepository reportedStatementRepository,
        Guid issuerId,
        FinancialStatementType statementType,
        IReadOnlyList<StatementLine> lines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyCollection<FinancialFact> facts,
        CancellationToken cancellationToken = default
    )
    {
        var found = new Dictionary<string, HashSet<(DateOnly Start, DateOnly End)>>();
        var readLines = lines.Where(OffStatementFigures.IsRead).ToList();
        var readIds = readLines
            .SelectMany(line => line.Concepts)
            .Select(concept => conceptIdByKey.GetValueOrDefault((concept.Taxonomy, concept.Tag)))
            .ToHashSet();
        var spans = facts
            .Where(fact =>
                fact.PeriodStart < fact.PeriodEnd
                && string.IsNullOrEmpty(fact.DimensionsKey)
                && readIds.Contains(fact.FinancialConceptId)
            )
            .GroupBy(fact => (Start: fact.PeriodStart, End: fact.PeriodEnd))
            .ToList();
        if (statementType == FinancialStatementType.IncomeStatement && spans.Count > 0)
        {
            var ends = spans.Select(period => period.Key.End).Distinct().ToList();
            var statements = (
                await reportedStatementRepository
                    .GetOfTheCompany()
                    .Where(statement =>
                        statement.EquityIssuerId == issuerId
                        && statement.Kind == ReportedStatementKind.Income
                        && !statement.IsParenthetical
                        && ends.Contains(statement.PrimaryPeriodEnd)
                    )
                    .Select(statement => new
                    {
                        statement.PrimaryPeriodEnd,
                        statement.FiledDate,
                        statement.Position,
                        statement.Payload,
                    })
                    .ToListAsync(cancellationToken)
            )
                .GroupBy(statement => statement.PrimaryPeriodEnd)
                .ToDictionary(
                    statement => statement.Key,
                    // The statement GetPrimaryByPeriodEnd reads for the period.
                    statement =>
                        statement
                            .OrderByDescending(filed => filed.FiledDate)
                            .ThenBy(filed => filed.Position)
                            .First()
                            .Payload
                )
                .Where(statement => !string.IsNullOrEmpty(statement.Value))
                .ToDictionary(
                    statement => statement.Key,
                    statement =>
                        JsonSerializer.Deserialize<ReportedStatementPayload>(statement.Value)
                );
            foreach (var period in spans)
            {
                if (
                    !statements.TryGetValue(period.Key.End, out var statement)
                    || OffStatementFigures.ColumnFor(statement, period.Key.Start, period.Key.End)
                        is not { } column
                )
                    continue;
                var figures = Figures(readLines, conceptIdByKey, LatestByConcept(period));
                foreach (
                    var alias in OffStatementFigures.Find(
                        statement,
                        column,
                        lines,
                        figures.Select(figure => figure.Figure).ToList()
                    )
                )
                {
                    if (!found.TryGetValue(alias, out var periods))
                        found[alias] = periods = [];
                    periods.Add(period.Key);
                }
            }
        }
        return found.ToDictionary(
            line => line.Key,
            line => (IReadOnlySet<(DateOnly Start, DateOnly End)>)line.Value
        );
    }

    // The facts of the statement's lines that its filer gives outside it, by line alias. A quarter
    // the filer presents no column for is judged on the longer period it is cut from, with that
    // period's own figures.
    private static async Task<Dictionary<string, FinancialFact>> OffStatement(
        FinancialFactRepository knownFacts,
        Guid issuerId,
        ReportedStatementPayload reported,
        (DateOnly Start, DateOnly End) span,
        IReadOnlyList<StatementLine> lines,
        IReadOnlyList<StatementLine> readLines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyCollection<FinancialFact> statementFacts,
        CancellationToken cancellationToken
    )
    {
        var shown = Figures(
            readLines,
            conceptIdByKey,
            LatestByConcept(
                statementFacts.Where(fact =>
                    string.IsNullOrEmpty(fact.DimensionsKey)
                    && fact.PeriodStart == span.Start
                    && fact.PeriodEnd == span.End
                )
            )
        );
        if (
            !shown.Exists(figure => OffStatementFigures.IsCandidate(figure.Figure.Alias))
            || OffStatementFigures.ColumnFor(reported, span.Start, span.End, orLonger: true)
                is not { } columnIndex
        )
            return [];

        var judged = shown;
        var column = reported.Columns[columnIndex];
        if (!OffStatementFigures.IsPeriodOf(column, span.Start, span.End))
        {
            // The incomes the statement adds up to are read even when the quarter shows none.
            var conceptIds = shown
                .Select(figure => figure.Fact.FinancialConceptId)
                .Concat(
                    readLines
                        .Where(line => !OffStatementFigures.IsCandidate(line.Alias))
                        .SelectMany(line => line.Concepts)
                        .Select(concept => (concept.Taxonomy, concept.Tag))
                        .Where(conceptIdByKey.ContainsKey)
                        .Select(concept => conceptIdByKey[concept])
                )
                .Distinct()
                .ToList();
            var longer = await knownFacts
                .GetConsolidatedByIssuerId(issuerId)
                .Where(fact =>
                    conceptIds.Contains(fact.FinancialConceptId)
                    && fact.PeriodEnd == span.End
                    && fact.PeriodStart < span.Start
                )
                .ToListAsync(cancellationToken);
            judged = Figures(
                readLines,
                conceptIdByKey,
                LatestByConcept(
                    longer.Where(fact =>
                        OffStatementFigures.IsPeriodOf(column, fact.PeriodStart, fact.PeriodEnd)
                    )
                )
            );
        }

        var found = OffStatementFigures.Find(
            reported,
            columnIndex,
            lines,
            judged.Select(figure => figure.Figure).ToList()
        );
        return shown
            .Where(figure => found.Contains(figure.Figure.Alias))
            .ToDictionary(figure => figure.Figure.Alias, figure => figure.Fact);
    }

    private static List<(OffStatementFigures.Figure Figure, FinancialFact Fact)> Figures(
        IReadOnlyList<StatementLine> readLines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> facts
    ) =>
        readLines
            .Select(line =>
                (line.Alias, Fact: StatementLineFacts.PickFact(line, conceptIdByKey, facts))
            )
            .Where(line => line.Fact != null)
            .Select(line =>
                (
                    new OffStatementFigures.Figure(line.Alias, line.Fact.Unit, line.Fact.Value),
                    line.Fact
                )
            )
            .ToList();

    private static Dictionary<Guid, FinancialFact> LatestByConcept(
        IEnumerable<FinancialFact> facts
    ) =>
        facts
            .GroupBy(fact => fact.FinancialConceptId)
            .ToDictionary(
                concept => concept.Key,
                concept =>
                    concept
                        .OrderBy(fact => FinancialFactSourcePriority.Rank(fact.Form))
                        .ThenByDescending(fact => fact.FiledDate)
                        .First()
            );

    private static async Task<Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid>> ConceptIds(
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyList<StatementLine> lines,
        CancellationToken cancellationToken
    )
    {
        var pairs = lines
            .SelectMany(line => line.Concepts)
            .Select(concept => (concept.Taxonomy, concept.Tag))
            .ToHashSet();
        var (taxonomies, tags) = StatementLineFacts.CollectConceptPairs(lines);
        // GetMatching returns the taxonomy x tag cross product; narrow to the exact pairs.
        return (
            await financialConceptRepository
                .GetMatching(taxonomies, tags)
                .Select(c => new
                {
                    c.Id,
                    c.Taxonomy,
                    c.Tag,
                })
                .ToListAsync(cancellationToken)
        ).Where(c => pairs.Contains((c.Taxonomy, c.Tag))).ToDictionary(c => (c.Taxonomy, c.Tag), c => c.Id);
    }

    private static async Task<Dictionary<Guid, FinancialFact>> FilerFacts(
        FinancialFactRepository knownFacts,
        FinancialConceptRepository financialConceptRepository,
        Guid issuerId,
        bool readsOneFiling,
        SecFiscalPeriod fiscalPeriod,
        IReadOnlyList<StatementLine> filerLines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyCollection<FinancialFact> statementFacts,
        (DateOnly Start, DateOnly End) span,
        CancellationToken cancellationToken
    )
    {
        var conceptIds = filerLines
            .Select(line => conceptIdByKey.GetValueOrDefault((line.Taxonomy, line.Tag)))
            .Where(id => id != Guid.Empty)
            .ToList();
        if (conceptIds.Count == 0)
            return [];

        // A quarter the filer states only year to date is derived from the cumulative spans of
        // its own fiscal year, so a flow statement loads the year up to its period end.
        var yearFloor = span.End.AddDays(-StatementLineFacts.MaxSupportedDurationDays);
        var isPoint = span.Start == span.End;
        var consolidated = knownFacts
            .GetConsolidatedByIssuerId(issuerId)
            .Where(f => conceptIds.Contains(f.FinancialConceptId) && f.PeriodEnd <= span.End);
        var candidates = await (
            isPoint
                ? consolidated.Where(f => f.PeriodEnd == span.End && f.PeriodStart == span.End)
                : consolidated.Where(f =>
                    f.PeriodStart >= yearFloor && f.PeriodEnd >= f.PeriodStart
                )
        ).ToListAsync(cancellationToken);
        // The filer's own balance lines read the filing the sheet's other lines read.
        var units = isPoint ? new SeriesUnits(candidates) : null;
        if (isPoint && readsOneFiling)
            candidates = (
                await SingleFilingSheetFacts.Load(
                    knownFacts,
                    financialConceptRepository,
                    [issuerId],
                    span.End,
                    cancellationToken: cancellationToken
                )
            ).ReadStatement(candidates, filerLines, conceptIdByKey, units);
        return FilerStatementLines.PickFacts(
            isPoint
                ? candidates
                : StatementQuarterDerivation.AppendDerived(
                    candidates,
                    null,
                    OperatingCashFlowQuarterEvidence.ConceptIds(conceptIdByKey)
                ),
            statementFacts,
            fiscalPeriod,
            units
        );
    }
}
