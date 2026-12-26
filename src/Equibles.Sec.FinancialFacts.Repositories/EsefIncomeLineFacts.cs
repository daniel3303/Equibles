using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

internal static class EsefIncomeLineFacts
{
    // Calculation links can cross into other comprehensive income and carry neither presentation
    // order nor labels, so the order is the package's own. It is chosen like the statement of an SEC
    // filing: from the newest report whose own period ends with the statement. The figures are the
    // latest filed for that exact period, whichever report restated them, so a later annual report
    // or another copy of the same one changes values and never which lines are shown.
    internal static async Task<FilerStatementLineFacts.Statement> Read(
        FinancialFactRepository knownFacts,
        FinancialConceptRepository concepts,
        Guid issuerId,
        IReadOnlyList<StatementLine> lines,
        IReadOnlyCollection<FinancialFact> statementFacts,
        (DateOnly Start, DateOnly End) span,
        DateOnly? knownOn,
        CancellationToken cancellationToken
    )
    {
        var currency = statementFacts
            .Where(fact =>
                fact.PeriodStart == span.Start
                && fact.PeriodEnd == span.End
                && fact.DimensionsKey == ""
                && CurrencyUnits.IsCurrency(fact.Unit)
            )
            .GroupBy(fact => fact.Unit)
            .OrderByDescending(unit => unit.Count())
            .ThenBy(unit => unit.Key, StringComparer.Ordinal)
            .FirstOrDefault()
            ?.Key;
        if (currency == null)
            return null;

        var presentation = (
            await knownFacts
                .GetEsefTaxonomyReads()
                .Where(read =>
                    read.IncomePresentation != null
                    && read.Document.EquityIssuerId == issuerId
                    && read.Document.ReportingForDate == span.End
                    && DocumentType.Esef.Contains(read.Document.DocumentType)
                    && (knownOn == null || read.Document.ReportingDate <= knownOn)
                )
                .OrderByDescending(read => read.Document.ReportingDate)
                .ThenByDescending(read => read.Document.AccessionNumber)
                .Select(read => read.IncomePresentation)
                .ToListAsync(cancellationToken)
        )
            .Select(EsefIncomePresentation.Read)
            .FirstOrDefault(read => read != null);
        if (presentation == null)
            return null;

        var ids = presentation.Rows.Select(row => row.ConceptId).ToList();
        var perShare = currency + "/shares";
        var presented = StatementLineFacts.PickCurrentlyReportedByConcept(
            await knownFacts
                .GetConsolidatedByIssuerId(issuerId)
                .Where(fact =>
                    ids.Contains(fact.FinancialConceptId)
                    && fact.PeriodType == FactPeriodType.Duration
                    && fact.PeriodStart == span.Start
                    && fact.PeriodEnd == span.End
                    && fact.FiscalPeriod == SecFiscalPeriod.FullYear
                    && (fact.Unit == currency || fact.Unit == perShare)
                )
                .ToListAsync(cancellationToken),
            SecFiscalPeriod.FullYear
        );

        var statementFactById = statementFacts
            .DistinctBy(fact => fact.FinancialConceptId)
            .ToDictionary(fact => fact.FinancialConceptId);
        var conceptIds = ids.Concat(statementFactById.Keys).Distinct().ToList();
        var keyById = (
            await concepts
                .GetAll()
                .Where(concept => conceptIds.Contains(concept.Id))
                .Select(concept => new
                {
                    concept.Id,
                    concept.Taxonomy,
                    concept.Tag,
                })
                .ToListAsync(cancellationToken)
        ).ToDictionary(concept => concept.Id, concept => (concept.Taxonomy, concept.Tag));
        var statementIdByKey = statementFactById
            .Keys.Where(keyById.ContainsKey)
            .ToDictionary(id => keyById[id]);

        // The concept each line shows can be another of its variants than the one presented in a row.
        var shownByLine = lines
            .Select(line =>
                (
                    Line: line,
                    StatementLineFacts
                        .PickConceptFact(line, statementIdByKey, statementFactById)
                        .Fact
                )
            )
            .Where(shown => shown.Fact != null)
            .ToDictionary(shown => shown.Line, shown => shown.Fact);
        // A figure worked out from several facts carries no stored concept, but the statement shows it.
        var shownFigures = shownByLine
            .Values.Concat(
                statementFactById.Values.Where(fact =>
                    !keyById.ContainsKey(fact.FinancialConceptId)
                )
            )
            .Where(fact => fact.PeriodStart == span.Start && fact.PeriodEnd == span.End)
            .Select(fact => (fact.Unit, fact.Value))
            .ToHashSet();
        var linesByKey = lines
            .SelectMany(line => line.Concepts.Select(c => (Key: (c.Taxonomy, c.Tag), Line: line)))
            .ToLookup(pair => pair.Key, pair => pair.Line);

        var ordered = new List<StatementLine>();
        var idByKey = new Dictionary<(FactTaxonomy, string), Guid>();
        var facts = new Dictionary<Guid, FinancialFact>();
        foreach (var row in presentation.Rows.Where(row => presented.ContainsKey(row.ConceptId)))
        {
            var fact = presented[row.ConceptId];
            var key = keyById[row.ConceptId];
            var covered = false;
            foreach (var line in linesByKey[key])
            {
                var shown = shownByLine.GetValueOrDefault(line);
                var isShownHere = shown == null || shown.FinancialConceptId == row.ConceptId;
                covered |= isShownHere;
                // A line showing another row of the report waits for that row.
                if (
                    ordered.Exists(placed => placed.Alias == line.Alias)
                    || !isShownHere && presented.ContainsKey(shown.FinancialConceptId)
                )
                    continue;
                if (
                    shown == null
                    || !isShownHere
                    || string.IsNullOrWhiteSpace(row.Label)
                    || !EsefLineLabels.IsWiderThanItsLine(key)
                )
                {
                    ordered.Add(line);
                    continue;
                }
                // A renamed line is a new object, so its figure travels with it for a caller that
                // matches the lines it passed in by reference.
                ordered.Add(
                    new StatementLine(line.Alias, line.Label, line.Concepts)
                    {
                        IsOffStatement = line.IsOffStatement,
                        FiledLabel = row.Label,
                    }
                );
                idByKey.TryAdd(key, shown.FinancialConceptId);
                facts.TryAdd(shown.FinancialConceptId, shown);
            }

            // A company-specific per-share concept alone does not establish a split basis, so only
            // the template's own per-share lines are shown.
            if (covered || fact.Unit != currency)
                continue;
            if (FilerStatementLines.RepeatsAShownFigure(fact.Unit, fact.Value, shownFigures))
            {
                // The line that already shows the figure stands in this row, unless it has one of its own.
                ordered.AddRange(
                    shownByLine
                        .Where(shown =>
                            shown.Value.Unit == fact.Unit
                            && shown.Value.Value == fact.Value
                            && !presented.ContainsKey(shown.Value.FinancialConceptId)
                            && !ordered.Exists(placed => placed.Alias == shown.Key.Alias)
                        )
                        .Select(shown => shown.Key)
                        .Take(1)
                );
                continue;
            }
            ordered.Add(
                new StatementLine(
                    $"{FilerStatementLines.AliasPrefix}{key.Taxonomy}:{key.Tag}",
                    string.IsNullOrWhiteSpace(row.Label)
                        ? EsefLineLabels.OfElement(key.Tag)
                        : row.Label,
                    [new(key.Taxonomy, key.Tag)]
                )
            );
            idByKey.TryAdd(key, row.ConceptId);
            facts.TryAdd(row.ConceptId, fact);
        }
        if (ordered.Count == 0)
            return null;
        var aliases = ordered.Select(line => line.Alias).ToHashSet();
        ordered.AddRange(lines.Where(line => !aliases.Contains(line.Alias)));
        return new FilerStatementLineFacts.Statement(ordered, idByKey, facts);
    }
}
