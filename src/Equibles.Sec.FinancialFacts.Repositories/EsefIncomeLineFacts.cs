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
                && fact.FiscalYear == span.End.Year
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

        var template = lines
            .SelectMany(line => line.Concepts.Select(c => (Key: (c.Taxonomy, c.Tag), Line: line)))
            .ToLookup(pair => pair.Key, pair => pair.Line);
        var ordered = new List<StatementLine>();
        var byKey = new Dictionary<(FactTaxonomy, string), Guid>();
        var facts = new Dictionary<Guid, FinancialFact>();
        var owners = candidates.Values.Any(row =>
            row.Taxonomy == FactTaxonomy.IfrsFull
            && row.Tag == "ProfitLossAttributableToOwnersOfParent"
            && anchors.Any(fact => fact.FinancialConceptId == row.Fact.FinancialConceptId)
        );
        foreach (var row in presentation.Rows)
        {
            if (!candidates.TryGetValue(row.ConceptId, out var item))
                continue;
            var key = (item.Taxonomy, item.Tag);
            // The template prefers owners' earnings. The consolidated profit above the two
            // attribution lines is a distinct disclosure, even when both amounts coincide.
            if (template.Contains(key) && !(owners && key == (FactTaxonomy.IfrsFull, "ProfitLoss")))
            {
                foreach (var line in template[key])
                    if (!ordered.Contains(line))
                        ordered.Add(line);
                continue;
            }

            // Per-share template rows anchor the order and retain the standard split rules.
            // A company-specific per-share concept alone does not establish a split basis.
            if (item.Fact.Unit != source.Unit)
                continue;
            var label = row.Label;
            if (string.IsNullOrWhiteSpace(label) && item.Taxonomy == FactTaxonomy.IfrsFull)
                label = StandardLabel(item.Tag);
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
        if (facts.Count == 0)
            return null;
        ordered.AddRange(lines.Except(ordered));
        return new FilerStatementLineFacts.Statement(ordered, byKey, facts);
    }

    // Global concept labels may come from a different report or a note about the timing
    // of sales. Use standard IFRS meanings where the package supplies no label.
    private static string StandardLabel(string tag) =>
        tag switch
        {
            "RevenueFromSaleOfGoods" => "Revenue from sale of goods",
            "RevenueFromRenderingOfServices" => "Revenue from rendering of services",
            "FinanceIncome" => "Finance income",
            "OtherIncome" => "Other income",
            "EmployeeBenefitsExpense" => "Employee benefits expense",
            "ProfitLoss" => "Profit (loss) for the year",
            "ProfitLossAttributableToNoncontrollingInterests" =>
                "Profit (loss) attributable to non-controlling interests",
            "ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod" =>
                "Share of profit (loss) of associates and joint ventures accounted for using the equity method",
            "ImpairmentLossImpairmentGainAndReversalOfImpairmentLossDeterminedInAccordanceWithIFRS9" =>
                "Impairment loss (gain) and reversal of impairment loss under IFRS 9",
            _ => tag,
        };
}
