using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

internal static class EsefIncomeLineFacts
{
    // Calculation links can cross into other comprehensive income and carry neither presentation
    // order nor labels. Only the exact document behind the current statement can supply those.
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
        var anchors = statementFacts
            .Where(fact =>
                fact.PeriodStart == span.Start
                && fact.PeriodEnd == span.End
                && fact.FiscalPeriod == SecFiscalPeriod.FullYear
                && fact.DimensionsKey == ""
                && CurrencyUnits.IsCurrency(fact.Unit)
            )
            .ToList();
        var sources = anchors
            .Select(f => (f.DocumentId, f.Unit, f.AccessionNumber, f.Form, f.FiledDate))
            .Distinct()
            .ToList();
        if (
            sources.Count != 1
            || sources[0].DocumentId is not { } documentId
            || sources[0].Form?.IsEsef() != true
            || sources[0].FiledDate > knownOn
        )
            return null;
        var source = sources[0];
        var json = await knownFacts
            .GetEsefTaxonomyReads()
            .Where(read =>
                read.DocumentId == documentId
                && read.Document.EquityIssuerId == issuerId
                && read.Document.ReportingForDate == span.End
                && read.Document.AccessionNumber == source.AccessionNumber
                && read.Document.DocumentType == source.Form
                && (knownOn == null || read.Document.ReportingDate <= knownOn)
            )
            .Select(read => read.IncomePresentation)
            .SingleOrDefaultAsync(cancellationToken);
        if (EsefIncomePresentation.Read(json) is not { } presentation)
            return null;

        var ids = presentation.Rows.Select(row => row.ConceptId).ToList();
        var perShare = source.Unit + "/shares";
        var eligible = await knownFacts
            .GetConsolidatedByIssuerId(issuerId)
            .Where(fact =>
                fact.DocumentId == documentId
                && ids.Contains(fact.FinancialConceptId)
                && fact.AccessionNumber == source.AccessionNumber
                && fact.Form == source.Form
                && fact.FiledDate == source.FiledDate
                && fact.PeriodType == FactPeriodType.Duration
                && fact.PeriodStart == span.Start
                && fact.PeriodEnd == span.End
                && fact.FiscalPeriod == SecFiscalPeriod.FullYear
                && (fact.Unit == source.Unit || fact.Unit == perShare)
            )
            .Select(fact => new
            {
                Fact = fact,
                fact.FinancialConcept.Tag,
                fact.FinancialConcept.Taxonomy,
            })
            .ToListAsync(cancellationToken);
        var candidates = eligible
            .GroupBy(row => row.Fact.FinancialConceptId)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        if (
            !candidates.Values.Any(row =>
                row.Taxonomy == FactTaxonomy.IfrsFull
                && row.Tag == "ProfitLoss"
                && row.Fact.Unit == source.Unit
            )
        )
            return null;

        // The concept each template line shows, which can be another of its variants than the one
        // the filing presents in this row.
        var shownFacts = statementFacts
            .DistinctBy(fact => fact.FinancialConceptId)
            .ToDictionary(fact => fact.FinancialConceptId);
        var shownIds = shownFacts.Keys.ToList();
        var shownKeys = (
            await concepts
                .GetAll()
                .Where(concept => shownIds.Contains(concept.Id))
                .Select(concept => new
                {
                    concept.Id,
                    concept.Taxonomy,
                    concept.Tag,
                })
                .ToListAsync(cancellationToken)
        ).ToDictionary(concept => (concept.Taxonomy, concept.Tag), concept => concept.Id);
        var template = lines
            .SelectMany(line => line.Concepts.Select(c => (Key: (c.Taxonomy, c.Tag), Line: line)))
            .ToLookup(pair => pair.Key, pair => pair.Line);
        var presentedKeys = candidates.Values.Select(item => (item.Taxonomy, item.Tag)).ToHashSet();

        var ordered = new List<StatementLine>();
        var filedLabels = new Dictionary<StatementLine, string>();
        var byKey = new Dictionary<(FactTaxonomy, string), Guid>();
        var facts = new Dictionary<Guid, FinancialFact>();
        foreach (var row in presentation.Rows)
        {
            if (!candidates.TryGetValue(row.ConceptId, out var item))
                continue;
            var key = (item.Taxonomy, item.Tag);
            var covered = false;
            foreach (var line in template[key])
            {
                var (concept, shown) = StatementLineFacts.PickConceptFact(
                    line,
                    shownKeys,
                    shownFacts
                );
                var isShownHere =
                    shown == null || concept != null && (concept.Taxonomy, concept.Tag) == key;
                covered |= isShownHere;
                // A line showing another row of the filing waits for that row.
                if (
                    !ordered.Contains(line)
                    && (
                        isShownHere
                        || concept == null
                        || !presentedKeys.Contains((concept.Taxonomy, concept.Tag))
                    )
                )
                    ordered.Add(line);
                if (isShownHere && !string.IsNullOrWhiteSpace(row.Label))
                    filedLabels.TryAdd(line, row.Label);
            }
            if (covered)
                continue;

            // Per-share template rows anchor the order and retain the standard split rules.
            // A company-specific per-share concept alone does not establish a split basis.
            if (item.Fact.Unit != source.Unit)
                continue;
            var label = row.Label;
            if (string.IsNullOrWhiteSpace(label) && item.Taxonomy == FactTaxonomy.IfrsFull)
                label = EsefLineLabels.OfIfrsElement(item.Tag);
            if (string.IsNullOrWhiteSpace(label))
                continue;
            ordered.Add(
                new StatementLine(
                    $"{FilerStatementLines.AliasPrefix}{item.Taxonomy}:{item.Tag}",
                    label,
                    [new(item.Taxonomy, item.Tag)]
                )
            );
            byKey.Add(key, row.ConceptId);
            facts.Add(row.ConceptId, item.Fact);
        }
        if (ordered.Count == 0)
            return null;
        ordered.AddRange(lines.Except(ordered));
        return new FilerStatementLineFacts.Statement(
            ordered.ConvertAll(line =>
                filedLabels.TryGetValue(line, out var filed)
                    ? new StatementLine(line.Alias, line.Label, line.Concepts)
                    {
                        IsOffStatement = line.IsOffStatement,
                        FiledLabel = filed,
                    }
                    : line
            ),
            byKey,
            facts
        );
    }
}
