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
    /// <summary>The statement's lines, filer lines included, and one fact per filer-line concept.</summary>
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
                .GetByIssuerId(issuerId)
                .Where(statement => statement.Kind == kind && !statement.IsParenthetical)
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
    /// show and loads the consolidated facts of the rows no line covers. Returns null when the
    /// filer states no such row, so the caller keeps its statement unchanged.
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
            .GetPrimaryByPeriodEnd(issuerId, kind, span.End)
            .Where(statement => knownOn == null || statement.FiledDate <= knownOn)
            .Select(statement => statement.Payload)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrEmpty(payload))
            return null;

        var merged = FilerStatementLines.Merge(
            lines,
            JsonSerializer.Deserialize<ReportedStatementPayload>(payload)
        );
        var filerLines = merged.Where(FilerStatementLines.IsFilerLine).ToList();
        if (filerLines.Count == 0)
            return null;

        var pairs = filerLines.Select(line => (line.Taxonomy, line.Tag)).ToHashSet();
        var (taxonomies, tags) = StatementLineFacts.CollectConceptPairs(filerLines);
        // GetMatching returns the taxonomy x tag cross product; narrow to the exact pairs.
        var conceptIdByKey = (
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
        if (conceptIdByKey.Count == 0)
            return null;

        var conceptIds = conceptIdByKey.Values.ToList();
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
        var facts = FilerStatementLines.PickFacts(
            isPoint ? candidates : StatementQuarterDerivation.AppendDerived(candidates),
            statementFacts,
            fiscalPeriod
        );
        return facts.Count == 0 ? null : new Statement(merged, conceptIdByKey, facts);
    }
}
