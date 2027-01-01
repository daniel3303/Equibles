using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.FiscalPeriods;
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

        public bool IsAtLeastAQuarter => Days >= FiscalPeriodSpanDays.MinQuarter;

        public bool IsYear =>
            Period == SecFiscalPeriod.FullYear
            && Days is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

        public bool IsQuarter =>
            Days is >= FiscalPeriodSpanDays.MinQuarter and <= FiscalPeriodSpanDays.MaxQuarter;

        public bool IsCumulative =>
            Days is >= FiscalPeriodSpanDays.MinHalfYear and <= FiscalPeriodSpanDays.MaxNineMonths;
    }

    // One annual report's own close. Start is null where the report measures no full year up to it.
    private sealed record Close(
        Guid Issuer,
        int Year,
        DateOnly End,
        DateOnly? Start,
        bool IsContradicted
    )
    {
        // A filing can stamp an older year with its own. The year is the one every other reader names the period by,
        // so a 52/53-week year that closes in the first days of January is the year before.
        public bool IsOwnYear =>
            Start is not { } start
            || ReportedFiscalPeriodResolver.Resolve(start, End, End.Month, End.Day)?.Year == Year;
    }

    /// <summary>
    /// The close of each fiscal year, keyed by the year its figures are stamped with, that the issuer's own annual
    /// report measures in full and that has a quarter reported on its own in it. The first quarter of the next year
    /// serves too, unless a report inside the year states only a half-year or nine months. A year has no entry where
    /// its reports disagree on the close, where a transition period is stamped with it too, or where no interim report
    /// states a quarter: a company that reports by year or half-year has no fourth quarter.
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
                // A transition period can be as short as a month.
                && f.PeriodEnd > f.PeriodStart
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
        var withoutQuarter = new HashSet<(Guid Issuer, DateOnly Start, DateOnly End)>();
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
            var form = filing.Key.Form;
            // What a filing reports is the period it ends with; the rest are comparatives.
            if (StatesFiscalClose(form))
            {
                closes.Add(CloseOf([.. filing]));
                continue;
            }
            var periods = filing.Where(span => span.IsAtLeastAQuarter).ToList();
            if (periods.Count == 0)
                continue;
            var end = periods.Max(span => span.End);
            if (IsNative(form) && periods.Exists(span => span.IsYear && span.End == end))
            {
                closes.Add(CloseOf(periods));
                continue;
            }
            if (!IsInterim(form))
                continue;

            // Outside 10-Qs, a quarter of sales alone can be a half-year reporter's trading update.
            var stated = periods.FindAll(span =>
                span.IsQuarter
                && (span.IsProfit || FinancialFactSourcePriority.IsInterimPeriodicForm(form))
            );
            quarters.UnionWith(
                stated
                    .Where(span => span.End == end)
                    .Select(span => (span.Issuer, span.Start, span.End))
            );
            withoutQuarter.UnionWith(
                periods
                    .Where(span =>
                        span.IsCumulative && !stated.Exists(quarter => quarter.End == span.End)
                    )
                    .Select(span => (span.Issuer, span.Start, span.End))
            );
        }

        var quartersByIssuer = quarters.ToLookup(quarter => quarter.Issuer);
        var withoutQuarterByIssuer = withoutQuarter.ToLookup(period => period.Issuer);
        var dates = new Dictionary<(Guid Issuer, int Year), DateOnly>();
        foreach (
            var year in closes
                .Where(close => close.IsOwnYear)
                .GroupBy(close => (close.Issuer, close.Year))
        )
        {
            if (
                year.Any(close => close.IsContradicted)
                || year.Select(close => close.End).Distinct().Count() > 1
                || year.Min(close => close.Start) is not { } start
            )
                continue;
            var end = year.First().End;
            var reported = quartersByIssuer[year.Key.Issuer].ToList();
            if (
                reported.Exists(quarter => quarter.Start >= start && quarter.End <= end)
                || (
                    reported.Exists(quarter => quarter.Start == end.AddDays(1))
                    && !withoutQuarterByIssuer[year.Key.Issuer]
                        .Any(period => period.Start >= start && period.End <= end)
                )
            )
                dates[year.Key] = end;
        }
        return dates;
    }

    /// <summary>
    /// The balances that answer for a fourth quarter, stamped as one. A year with a proven close gives those of that
    /// date alone, the ones filed as the quarter's own before the year's, and none where no balance has that date. Any
    /// other year gives those filed as the quarter's own. Every other balance is left out.
    /// </summary>
    /// <param name="balances">The balances of one line, before or after the pick among its versions.</param>
    /// <param name="closes">What <see cref="Load"/> gave for their issuers.</param>
    public static List<FinancialFact> FourthQuarterBalances(
        IEnumerable<FinancialFact> balances,
        IReadOnlyDictionary<(Guid Issuer, int Year), DateOnly> closes
    ) =>
        balances
            .Where(f => f.PeriodStart == f.PeriodEnd)
            .GroupBy(f => (f.EquityIssuerId, f.FiscalYear))
            .SelectMany(year =>
            {
                var filed = year.Where(f => f.FiscalPeriod == SecFiscalPeriod.Q4).ToList();
                if (!closes.TryGetValue(year.Key, out var close))
                    return filed;
                // An annual report can stamp the year before's comparative as its own fourth quarter, so a stamp on
                // another day never stands in for a missing year-end balance.
                var atClose = filed.FindAll(f => f.PeriodEnd == close);
                return atClose.Count > 0
                    ? atClose
                    : year.Where(f =>
                            f.FiscalPeriod == SecFiscalPeriod.FullYear && f.PeriodEnd == close
                        )
                        .Select(f => f.Restamped(f.FiscalYear, SecFiscalPeriod.Q4))
                        .ToList();
            })
            .ToList();

    private static List<string> TagsOf(HalfYearEvidenceKind kind) =>
        HalfYearReporting
            .EvidenceConcepts.Where(concept => concept.Value == kind)
            .Select(concept => concept.Key.Tag)
            .Distinct()
            .ToList();

    private static Close CloseOf(IReadOnlyCollection<Span> filing)
    {
        var end = filing.Max(span => span.End);
        var own = filing.Where(span => span.End == end).ToList();
        return new Close(
            own[0].Issuer,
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
    }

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
        form != null
        && DocumentType.FromValue(form.Value) != null
        && form != DocumentType.Other
        && form != DocumentType.EsefAnnualReport
        && !SecForms.IsEdgar(form);
}
