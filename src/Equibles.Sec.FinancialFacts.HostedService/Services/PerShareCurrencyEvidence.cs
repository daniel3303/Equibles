using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// What the store knows about the currency of a European report's per-share figures. Read it while the issuer is held
/// (<see cref="BalanceSheetRefusalGate.HoldEsef"/>), or another file of the report can settle a figure in between.
/// </summary>
internal static class PerShareCurrencyEvidence
{
    /// <summary>A figure whatever its unit, by the concept it is stored under, so a filer's own line is found too.</summary>
    internal readonly record struct FigureKey(
        FactTaxonomy Taxonomy,
        string Tag,
        DateOnly Start,
        DateOnly End,
        string Dimensions
    )
    {
        public static FigureKey Of(ParsedXbrlFact fact) =>
            XbrlFactExtractionService.TryResolveConcept(fact, out var taxonomy, out var tag)
                ? new(
                    taxonomy,
                    tag,
                    fact.PeriodStart,
                    fact.PeriodEnd,
                    XbrlDimensionsKey.Compute(fact.Dimensions)
                )
                : default;
    }

    /// <summary>
    /// The currencies the issuer's European reports for other periods state money in, every one of a report that states
    /// several. A copy of the same report repeats its tagging and is no second opinion.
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
            .Select(fact => fact.Unit)
            .Distinct()
            .ToListAsync(cancellationToken);
        return units.Where(PerShareScale.IsMoney).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Gives the figures of an xBRL-JSON report, which has no page, the currency its inline file came to: the one that
    /// stores the same amount, or withheld it. A file this version has read speaks before one it has not. One read
    /// earlier can hold a figure in two currencies, which tells nothing; its own read sends this copy back.
    /// </summary>
    public static async Task TakeFromInlineCopy(
        EquiblesFinancialDbContext dbContext,
        Document document,
        IReadOnlyCollection<ParsedXbrlFact> figures,
        CancellationToken cancellationToken
    )
    {
        // A retried publication passes the same figures, and the copy a failed attempt followed can be gone.
        foreach (var figure in figures)
            figure.PrintedCurrencies = [];
        var copies = await Copies(dbContext, document)
            .Where(copy => copy.XbrlType != XbrlType.JsonXbrl)
            .Select(copy => new { copy.Id, copy.XbrlFactsVersion })
            .ToListAsync(cancellationToken);
        if (copies.Count == 0)
            return;
        var settled = copies
            .Where(copy =>
                copy.XbrlFactsVersion >= XbrlFactExtractionService.PerShareCurrencyVersion
            )
            .Select(copy => copy.Id)
            .ToHashSet();
        var stated = (
            await Figures(
                dbContext,
                document.EquityIssuerId,
                copies.Select(copy => copy.Id).ToList(),
                cancellationToken
            )
        ).ToLookup(row => (row.Key, row.Value));
        foreach (var figure in figures)
        {
            var rows = stated[(FigureKey.Of(figure), figure.Value)].ToList();
            var read = rows.Where(row => settled.Contains(row.DocumentId)).ToList();
            figure.PrintedCurrencies = (read.Count > 0 ? read : rows)
                .Select(row => row.Currency)
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// The per-share figures these documents store, and those the ledger holds for them, which it keeps as filed.
    /// </summary>
    public static async Task<
        List<(Guid DocumentId, FigureKey Key, decimal Value, string Currency)>
    > Figures(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        List<Guid> documents,
        CancellationToken cancellationToken
    )
    {
        var stored = await dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.DocumentId != null
                && documents.Contains(fact.DocumentId.Value)
                && fact.Unit.EndsWith("/shares")
            )
            .Select(fact => new
            {
                DocumentId = fact.DocumentId.Value,
                fact.FinancialConcept.Taxonomy,
                fact.FinancialConcept.Tag,
                fact.PeriodStart,
                fact.PeriodEnd,
                fact.DimensionsKey,
                fact.Value,
                fact.Unit,
            })
            .ToListAsync(cancellationToken);
        var refused = await dbContext
            .Set<FinancialFactRefusal>()
            .Where(row =>
                row.EquityIssuerId == issuerId
                && row.DocumentId != null
                && documents.Contains(row.DocumentId.Value)
                && row.Unit.EndsWith("/shares")
            )
            .Select(row => new
            {
                DocumentId = row.DocumentId.Value,
                row.FinancialConcept.Taxonomy,
                row.FinancialConcept.Tag,
                row.PeriodStart,
                row.PeriodEnd,
                row.DimensionsKey,
                row.Value,
                row.Unit,
            })
            .ToListAsync(cancellationToken);
        return stored
            .Concat(refused)
            .Where(row => PerShareCurrency.Of(row.Unit) != null)
            .Select(row =>
                (
                    row.DocumentId,
                    new FigureKey(
                        row.Taxonomy,
                        row.Tag,
                        row.PeriodStart,
                        row.PeriodEnd,
                        row.DimensionsKey
                    ),
                    row.Value,
                    PerShareCurrency.Of(row.Unit)
                )
            )
            .ToList();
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
