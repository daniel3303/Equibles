using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Where a company that reports quarters closes its fourth one. A balance at a fiscal year's end is stored under the
/// year alone, so a reader asked for the fourth quarter shows the year's balance of exactly this date. One verdict
/// for every reader, so a balance answers for the quarter on each surface or on none.
/// </summary>
public static class QuarterlyBalanceDates
{
    private static readonly List<FactTaxonomy> Taxonomies =
    [
        .. HalfYearReporting.EvidenceConcepts.Keys.Select(concept => concept.Taxonomy).Distinct(),
    ];
    private static readonly List<string> ProfitTags = TagsOf(HalfYearEvidenceKind.Profit);
    private static readonly List<string> IncomeTags =
    [
        .. TagsOf(HalfYearEvidenceKind.Income),
        .. ProfitTags,
    ];

    private sealed record Span(
        Guid Issuer,
        DocumentType Form,
        DateOnly Filed,
        int Year,
        SecFiscalPeriod Period,
        DateOnly Start,
        DateOnly End,
        bool IsProfit
    )
    {
        private int Days => End.DayNumber - Start.DayNumber;

        public bool IsYear =>
            Period == SecFiscalPeriod.FullYear
            && Days is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

        public bool IsQuarter =>
            Days is >= FiscalPeriodSpanDays.MinQuarter and <= FiscalPeriodSpanDays.MaxQuarter;
    }

    // One annual report's own close. Start is null where the report measures no full year up to it.
    private sealed record Close(
        Guid Issuer,
        int Year,
        DateOnly End,
        DateOnly? Start,
        bool IsContradicted
    );

    /// <summary>
    /// The close of each fiscal year, keyed by the year its figures are stamped with, that the issuer's own annual
    /// report measures in full and that has a quarter reported on its own in it, or as the first of the next year. A
    /// year has no entry where its reports disagree on the close, where a transition period is stamped with it too, or
    /// where no interim report states a quarter: a company that reports by year or half-year has no fourth quarter.
    /// The verdict takes one query, however many issuers it covers.
    /// </summary>
    /// <param name="consolidated">
    /// Every consolidated fact of the issuers asked about, not only the line being read: the verdict rests on their
    /// income lines. Any cut by date or form hides evidence.
    /// </param>
    public static async Task<IReadOnlyDictionary<(Guid Issuer, int Year), DateOnly>> Load(
        IQueryable<FinancialFact> consolidated,
        CancellationToken cancellationToken = default
    )
    {
        // A filing is told by its form and day, never its accession, which the covering index leaves out.
        var spans = await consolidated
            .Where(f =>
                Taxonomies.Contains(f.FinancialConcept.Taxonomy)
                && IncomeTags.Contains(f.FinancialConcept.Tag)
                && f.PeriodType == FactPeriodType.Duration
                && f.PeriodEnd >= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinQuarter)
                && f.PeriodEnd <= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MaxAnnual)
                && f.PeriodEnd <= f.FiledDate
            )
            .Select(f => new
            {
                f.EquityIssuerId,
                f.Form,
                f.FiledDate,
                f.FiscalYear,
                f.FiscalPeriod,
                f.PeriodStart,
                f.PeriodEnd,
                IsProfit = ProfitTags.Contains(f.FinancialConcept.Tag),
            })
            .Distinct()
            .ToListAsync(cancellationToken);

        var closes = new List<Close>();
        var quarters = new HashSet<(Guid Issuer, DateOnly Start, DateOnly End)>();
        foreach (
            var filing in spans
                .Select(f => new Span(
                    f.EquityIssuerId,
                    f.Form,
                    f.FiledDate,
                    f.FiscalYear,
                    f.FiscalPeriod,
                    f.PeriodStart,
                    f.PeriodEnd,
                    f.IsProfit
                ))
                .GroupBy(span => (span.Issuer, span.Form, span.Filed))
        )
        {
            // What a filing reports is the period it ends with; the rest are comparatives.
            var end = filing.Max(span => span.End);
            var own = filing.Where(span => span.End == end).ToList();
            var form = filing.Key.Form;
            if (StatesFiscalClose(form) || (IsNative(form) && own.Exists(span => span.IsYear)))
                closes.Add(CloseOf([.. filing], own, end));
            else if (IsInterim(form))
                quarters.UnionWith(
                    own.Where(span =>
                            span.IsQuarter
                            // Outside 10-Qs, a quarter of sales alone can be a half-year reporter's trading update.
                            && (
                                span.IsProfit
                                || FinancialFactSourcePriority.IsInterimPeriodicForm(form)
                            )
                        )
                        .Select(span => (span.Issuer, span.Start, span.End))
                );
        }

        var quartersByIssuer = quarters.ToLookup(quarter => quarter.Issuer);
        var dates = new Dictionary<(Guid Issuer, int Year), DateOnly>();
        foreach (
            var year in closes
                // A late amendment can restamp an older close, whose smallest stamp is its own year.
                .GroupBy(close => (close.Issuer, close.End))
                .Select(versions => new Close(
                    versions.Key.Issuer,
                    versions.Min(close => close.Year),
                    versions.Key.End,
                    versions.Min(close => close.Start),
                    versions.Any(close => close.IsContradicted)
                ))
                .GroupBy(close => (close.Issuer, close.Year))
        )
        {
            if (year.Count() > 1 || year.Single() is not { IsContradicted: false } close)
                continue;
            if (
                close.Start is { } start
                && quartersByIssuer[close.Issuer]
                    .Any(quarter =>
                        (quarter.Start >= start && quarter.End <= close.End)
                        || quarter.Start == close.End.AddDays(1)
                    )
            )
                dates[year.Key] = close.End;
        }
        return dates;
    }

    private static List<string> TagsOf(HalfYearEvidenceKind kind) =>
        HalfYearReporting
            .EvidenceConcepts.Where(concept => concept.Value == kind)
            .Select(concept => concept.Key.Tag)
            .Distinct()
            .ToList();

    private static Close CloseOf(
        IReadOnlyCollection<Span> filing,
        IReadOnlyCollection<Span> own,
        DateOnly end
    ) =>
        new(
            own.First().Issuer,
            own.Min(span => span.Year),
            end,
            own.Where(span => span.IsYear).Min(span => (DateOnly?)span.Start),
            // A comparative year ends a year earlier; two full years that end closer are two closes of one.
            filing.Any(span =>
                span.IsYear
                && span.End != end
                && end.DayNumber - span.End.DayNumber < FiscalPeriodSpanDays.MinAnnual
            )
        );

    // A transition report states a close too: it proves no year, and it contradicts one stamped alike.
    private static bool StatesFiscalClose(DocumentType form) =>
        FinancialFactSourcePriority.IsAnnualPeriodicForm(form)
        || form == DocumentType.EsefAnnualReport
        || form == DocumentType.TenKT
        || form == DocumentType.TenKTa;

    private static bool IsInterim(DocumentType form) =>
        FinancialFactSourcePriority.IsInterimPeriodicForm(form)
        || InterimReportForms.SixKOnly.Contains(form)
        || IsNative(form);

    // A form of another regulator, which a host registers, says nothing of the period it reports. Its figures do.
    private static bool IsNative(DocumentType form) =>
        form != DocumentType.Other
        && !SecForms.IsEdgar(StatementTableForms.Filed(form))
        && form != DocumentType.EsefAnnualReport;
}
