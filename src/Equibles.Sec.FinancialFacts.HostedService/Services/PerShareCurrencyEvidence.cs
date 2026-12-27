using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>What the store knows about the currency of a European report's per-share figures.</summary>
internal static class PerShareCurrencyEvidence
{
    /// <summary>
    /// The currencies the issuer's European reports for other periods state all their money in. A copy of the same
    /// report repeats its tagging and is no second opinion.
    /// </summary>
    public static async Task<IReadOnlySet<string>> OtherReportCurrencies(
        EquiblesFinancialDbContext dbContext,
        Document document,
        CancellationToken cancellationToken
    )
    {
        var units = await dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == document.EquityIssuerId
                && fact.DimensionsKey == ""
                && fact.Unit.Length == 3
                && fact.DocumentId != document.Id
                && fact.Document.ReportingForDate != document.ReportingForDate
                && (
                    fact.Form == DocumentType.EsefAnnualReport
                    || fact.Form == DocumentType.EsefReport
                )
            )
            .Select(fact => new { fact.DocumentId, fact.Unit })
            .Distinct()
            .ToListAsync(cancellationToken);
        return units
            .Where(row => row.Unit.All(char.IsAsciiLetterUpper))
            .GroupBy(row => row.DocumentId, row => row.Unit)
            .Where(report => report.Count() == 1)
            .Select(report => report.Single())
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Gives the figures of an xBRL-JSON report, which has no page, the currency its inline copy came to: the one the
    /// copy stores the same amount in, or withheld it in. A copy an older reader read has none to give.
    /// </summary>
    public static async Task TakeFromInlineCopy(
        EquiblesFinancialDbContext dbContext,
        Document document,
        IReadOnlyCollection<ParsedXbrlFact> figures,
        CancellationToken cancellationToken
    )
    {
        var copies = await Copies(dbContext, document)
            .Where(copy =>
                copy.XbrlType != XbrlType.JsonXbrl
                && copy.XbrlFactsVersion >= XbrlFactExtractionService.PerShareCurrencyVersion
            )
            .Select(copy => (Guid?)copy.Id)
            .ToListAsync(cancellationToken);
        if (copies.Count == 0)
            return;
        var tags = figures.Select(figure => figure.Tag).Distinct().ToList();
        var stored = await dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                copies.Contains(fact.DocumentId)
                && fact.Unit.EndsWith("/shares")
                && tags.Contains(fact.FinancialConcept.Tag)
            )
            .Select(fact => new
            {
                fact.FinancialConcept.Tag,
                fact.PeriodStart,
                fact.PeriodEnd,
                fact.DimensionsKey,
                fact.Value,
                fact.Unit,
            })
            .ToListAsync(cancellationToken);
        // The ledger holds a corrected or withheld figure as filed.
        var refused = await dbContext
            .Set<FinancialFactRefusal>()
            .Where(row =>
                row.EquityIssuerId == document.EquityIssuerId
                && copies.Contains(row.DocumentId)
                && row.Unit.EndsWith("/shares")
                && tags.Contains(row.FinancialConcept.Tag)
            )
            .Select(row => new
            {
                row.FinancialConcept.Tag,
                row.PeriodStart,
                row.PeriodEnd,
                row.DimensionsKey,
                row.Value,
                row.Unit,
            })
            .ToListAsync(cancellationToken);
        var units = stored
            .Concat(refused)
            .ToLookup(
                row => (row.Tag, row.PeriodStart, row.PeriodEnd, row.DimensionsKey, row.Value),
                row => PerShareCurrency.Of(row.Unit)
            );
        foreach (var figure in figures)
            figure.PrintedCurrencies = units[
                (
                    figure.Tag,
                    figure.PeriodStart,
                    figure.PeriodEnd,
                    XbrlDimensionsKey.Compute(figure.Dimensions),
                    figure.Value
                )
            ]
                .Where(currency => currency != null)
                .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The issuer's other files of the same European report.</summary>
    public static IQueryable<Document> Copies(
        EquiblesFinancialDbContext dbContext,
        Document document
    ) =>
        dbContext
            .Set<Document>()
            .Where(copy =>
                copy.EquityIssuerId == document.EquityIssuerId
                && copy.Id != document.Id
                && copy.ReportingForDate == document.ReportingForDate
                && (
                    copy.DocumentType == DocumentType.EsefAnnualReport
                    || copy.DocumentType == DocumentType.EsefReport
                )
            );
}
