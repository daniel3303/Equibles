using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

public class HalfYearReportingTests
{
    // Stands for the half-year report a host collects from a national regulator.
    private static readonly DocumentType National = new("NationalReport", "National report");
    private static readonly InterimReportForms Forms = new(National);

    private readonly FinancialConcept _revenue = Ifrs("Revenue");
    private readonly FinancialConcept _profit = Ifrs("ProfitLoss");
    private readonly List<FinancialFact> _facts = [];

    // Diversified Energy and Chaince Digital moved to 10-Qs in 2026, which state 2025 by quarters too, so a reader of
    // an earlier day still gets the half-years of 2025 and a reader of today does not. In June 2026 the only report on
    // record of KE Holdings' first six months of 2025 states them for its cash flow alone, beside no quarter.
    [Theory]
    [InlineData("HSBC", null, "2023 2024 2025 2026")]
    [InlineData("Sanofi", null, "2024 2025 2026")]
    [InlineData("Nanobiotix", null, "2024 2025 2026")]
    [InlineData("Diversified Energy", "2025-12-31", "2023 2024 2025")]
    [InlineData("Diversified Energy", null, "2023 2024")]
    [InlineData("Chaince Digital", "2026-01-31", "2024 2025")]
    [InlineData("Chaince Digital", null, "2024")]
    [InlineData("UBS", "2025-12-31", "")]
    [InlineData("UBS", null, "2026")]
    [InlineData("KE Holdings", "2026-06-30", "")]
    [InlineData("KE Holdings", null, "")]
    public void FirstHalfYears_RecordedFilings_AreTheYearsReportedByHalves(
        string company,
        string filedBy,
        string years
    )
    {
        var recorded = RecordedHalfYears.Of(company, filedBy);

        var reporting = HalfYearFilings.Judge(recorded.Facts, recorded.Concepts);

        string.Join(' ', reporting.FirstHalfYears.Keys.Order()).Should().Be(years);
        reporting.FirstHalfYears.Values.Should().NotContain(true);
        // Every line of the recording stands on the same halves as the income lines that prove them.
        FirstHalves(reporting, recorded.Facts)
            .Select(f => f.FiscalYear)
            .Distinct()
            .Order()
            .Should()
            .Equal(reporting.FirstHalfYears.Keys.Order());
    }

    // A company with a calendar year: its annual report for 2024, then in August 2025 an interim report of the first
    // half beside the first half of 2024. Each case changes one thing about them.
    [Theory]
    [InlineData("as-filed", true)]
    [InlineData("starts-four-days-into-the-year", true)]
    [InlineData("national-report-without-the-year-before", true)]
    [InlineData("prospectus-repeated-by-an-interim-report", true)]
    [InlineData("without-the-year-before", false)]
    [InlineData("prospectus", false)]
    [InlineData("transition-report", false)]
    [InlineData("starts-with-another-quarter", false)]
    [InlineData("beside-a-quarter", false)]
    [InlineData("beside-a-segments-quarter", false)]
    [InlineData("national-report-beside-a-segments-quarter", false)]
    [InlineData("nine-months-later", false)]
    [InlineData("own-quarter-later", false)]
    [InlineData("10-q-later", false)]
    public void Read_SixMonthsOfRevenue_AreAHalfYearWhereAnInterimReportStatesThemAsAPeriod(
        string shape,
        bool isHalfYear
    )
    {
        File(DocumentType.TwentyF, "2025-03-20", (_revenue, "2024-01-01", "2024-12-31", 1_000m));
        var form = shape switch
        {
            "prospectus" or "prospectus-repeated-by-an-interim-report" => DocumentType.FOne,
            "transition-report" => DocumentType.TwentyFa,
            _ when shape.StartsWith("national") => National,
            _ => DocumentType.SixK,
        };
        var (start, end) = shape switch
        {
            "starts-four-days-into-the-year" => ("2025-01-05", "2025-07-05"),
            "starts-with-another-quarter" => ("2025-04-01", "2025-09-30"),
            _ => ("2025-01-01", "2025-06-30"),
        };
        File(form, "2025-08-20", (_revenue, start, end, 520m));
        if (!shape.EndsWith("without-the-year-before"))
        {
            var yearBefore = Day(start).AddYears(-1).ToString("yyyy-MM-dd");
            var yearBeforeEnd = Day(end).AddYears(-1).ToString("yyyy-MM-dd");
            File(form, "2025-08-20", (_revenue, yearBefore, yearBeforeEnd, 480m));
        }
        switch (shape)
        {
            case "prospectus-repeated-by-an-interim-report":
                File(
                    DocumentType.SixK,
                    "2026-08-20",
                    (_revenue, "2025-01-01", "2025-06-30", 520m),
                    (_revenue, "2026-01-01", "2026-06-30", 560m)
                );
                File(
                    DocumentType.TwentyF,
                    "2026-03-20",
                    (_revenue, "2025-01-01", "2025-12-31", 1_100m)
                );
                break;
            case "beside-a-quarter":
                File(form, "2025-08-20", (_profit, "2025-04-01", "2025-06-30", 30m));
                break;
            case "beside-a-segments-quarter":
            case "national-report-beside-a-segments-quarter":
                File(form, "2025-08-20", (_profit, "2025-04-01", "2025-06-30", 30m));
                _facts[^1].DimensionsKey = "segment";
                break;
            case "nine-months-later":
                File(form, "2025-11-20", (_revenue, "2025-01-01", "2025-09-30", 790m));
                break;
            case "own-quarter-later":
                File(form, "2025-11-20", (_revenue, "2025-07-01", "2025-09-30", 270m));
                break;
            case "10-q-later":
                File(DocumentType.TenQ, "2026-05-10", (_revenue, "2025-01-01", "2025-06-30", 520m));
                break;
        }

        FirstHalves(Judge(), _facts).Any(f => f.PeriodStart.Year == 2025).Should().Be(isHalfYear);
    }

    // A figure of nine months makes the six months of its own line a running total; the other lines keep their half,
    // and so does the year.
    [Fact]
    public void Read_OneLineWithNineMonths_LeavesTheOtherLinesTheirHalf()
    {
        FileYearAndHalves();
        File(DocumentType.SixK, "2025-11-20", (_revenue, "2025-01-01", "2025-09-30", 790m));

        var reporting = Judge();

        FirstHalves(reporting, _facts)
            .Where(f => f.FiscalYear == 2025)
            .Should()
            .ContainSingle()
            .Which.FinancialConceptId.Should()
            .Be(_profit.Id);
        reporting.FirstHalfYears.Should().ContainKey(2025);
    }

    // A quarter of a profit elsewhere in the year marks it, so that a reader shows its quarters before its half-years.
    [Fact]
    public void FirstHalfYears_AQuarterOfAProfitInAnotherReport_MarksTheYear()
    {
        FileYearAndHalves();
        File(DocumentType.SixK, "2025-05-20", (_profit, "2025-01-01", "2025-03-31", 20m));

        Judge()
            .FirstHalfYears.Should()
            .BeEquivalentTo(new Dictionary<int, bool> { [2024] = false, [2025] = true });
    }

    // UBS stated quarters of its profit until 2025, and Diversified Energy does since it moved to 10-Qs in 2026.
    [Theory]
    [InlineData("HSBC", null, true)]
    [InlineData("Sanofi", null, true)]
    [InlineData("Diversified Energy", "2025-12-31", true)]
    [InlineData("Diversified Energy", null, false)]
    [InlineData("UBS", null, false)]
    [InlineData("KE Holdings", null, false)]
    public void StatesOnlyHalfYears_RecordedFilings_IsFalseWithAQuarterOfAProfit(
        string company,
        string filedBy,
        bool expected
    )
    {
        var recorded = RecordedHalfYears.Of(company, filedBy);

        HalfYearFilings
            .Judge(recorded.Facts, recorded.Concepts)
            .StatesOnlyHalfYears.Should()
            .Be(expected);
    }

    [Fact]
    public void StatesOnlyHalfYears_AQuarterOfRevenueAlone_StaysTrue()
    {
        FileYearAndHalves();
        File(DocumentType.SixK, "2025-05-20", (_revenue, "2025-01-01", "2025-03-31", 250m));

        Judge().StatesOnlyHalfYears.Should().BeTrue();
    }

    // The order says which period of a year is its latest. A first half ends with the second quarter: it comes after
    // the quarter in a year reported by half-years, and before it in one that states quarters of a profit too.
    [Theory]
    [InlineData(false, false, "FullYear Q4 Q3 H1 Q2 Q1")]
    [InlineData(false, true, "FullYear H2 Q4 Q3 H1 Q2 Q1")]
    [InlineData(true, true, "FullYear H2 Q4 Q3 Q2 H1 Q1")]
    public void OfferedPeriods_AYearWithAHalf_PlacesItAmongTheQuarters(
        bool statesQuarters,
        bool secondHalves,
        string expected
    )
    {
        FileYearAndHalves();
        if (statesQuarters)
            File(DocumentType.SixK, "2025-05-20", (_profit, "2025-01-01", "2025-03-31", 20m));
        SecFiscalPeriod[] stamped =
        [
            SecFiscalPeriod.Q2,
            SecFiscalPeriod.FullYear,
            SecFiscalPeriod.Q1,
            SecFiscalPeriod.Q4,
            SecFiscalPeriod.Q3,
        ];

        var offered = Judge()
            .OfferedPeriods(stamped.Select(period => (2025, period)), [2025], secondHalves);

        string.Join(' ', offered.Select(p => p.FiscalPeriod)).Should().Be(expected);
    }

    // The six months of 2023 are no half-year on record, and 2025 has no annual report yet to end a second half.
    [Fact]
    public void OfferedPeriods_SeveralYears_AddsOnlyTheHalvesOnRecord()
    {
        FileYearAndHalves();

        var offered = Judge()
            .OfferedPeriods(
                [
                    (2024, SecFiscalPeriod.FullYear),
                    (2023, SecFiscalPeriod.Q2),
                    (2025, SecFiscalPeriod.Q2),
                    (2024, SecFiscalPeriod.Q2),
                ],
                [2023, 2024, 2025],
                secondHalves: true
            );

        offered
            .Should()
            .Equal(
                (2025, SecFiscalPeriod.H1),
                (2025, SecFiscalPeriod.Q2),
                (2024, SecFiscalPeriod.FullYear),
                (2024, SecFiscalPeriod.H2),
                (2024, SecFiscalPeriod.H1),
                (2024, SecFiscalPeriod.Q2),
                (2023, SecFiscalPeriod.Q2)
            );
    }

    // Only a figure of an interim report can be a half-year, so a company with 10-Qs never has its evidence loaded.
    [Theory]
    [InlineData("SixK", true)]
    [InlineData("TenQ", false)]
    [InlineData("TwentyF", false)]
    public void MayHold_SixMonthsOfCashFlow_DependsOnTheForm(string form, bool expected)
    {
        File(
            DocumentType.FromValue(form),
            "2025-08-20",
            (Ifrs("CashFlowsFromUsedInOperatingActivities"), "2025-01-01", "2025-06-30", 90m)
        );

        HalfYearReporting.MayHold(_facts, Forms).Should().Be(expected);
    }

    // The year 1,100 less the first half of 520, unless the two need not measure one thing.
    [Theory]
    [InlineData("as-filed", 580)]
    [InlineData("year-restated-by-rounding", 581)]
    [InlineData("year-under-another-tag-with-its-value", 580)]
    [InlineData("discontinued-operations-in-both", 580)]
    [InlineData("year-restated", null)]
    [InlineData("half-restated", null)]
    [InlineData("year-under-another-tag", null)]
    [InlineData("discontinued-operations-in-the-year-only", null)]
    [InlineData("per-share", null)]
    [InlineData("other-currency", null)]
    [InlineData("half-from-a-statement-table", null)]
    [InlineData("negative", null)]
    public void WorkOutSecondHalf_AYearAndItsFirstHalf_SubtractsOnlyFiguresOfOneMeasure(
        string shape,
        int? expected
    )
    {
        var discontinued = Ifrs("ProfitLossFromDiscontinuedOperations");
        FileYearAndHalves();
        File(DocumentType.TwentyF, "2026-03-20", (_revenue, "2025-01-01", "2025-12-31", 1_100m));
        var year = _facts[^1];
        switch (shape)
        {
            case "year-restated-by-rounding":
                File(
                    DocumentType.TwentyF,
                    "2027-03-20",
                    (_revenue, "2025-01-01", "2025-12-31", 1_101m)
                );
                year = _facts[^1];
                break;
            case "year-restated":
                File(
                    DocumentType.TwentyF,
                    "2027-03-20",
                    (_revenue, "2025-01-01", "2025-12-31", 1_150m)
                );
                year = _facts[^1];
                break;
            case "half-restated":
                File(
                    DocumentType.SixK,
                    "2026-08-20",
                    (_revenue, "2025-01-01", "2025-06-30", 500m),
                    (_revenue, "2026-01-01", "2026-06-30", 560m)
                );
                break;
            case "year-under-another-tag-with-its-value":
            case "year-under-another-tag":
                File(
                    DocumentType.TwentyF,
                    "2026-03-20",
                    (
                        Ifrs("RevenueFromContractsWithCustomers"),
                        "2025-01-01",
                        "2025-12-31",
                        shape == "year-under-another-tag" ? 1_098m : 1_100m
                    )
                );
                year = _facts[^1];
                break;
            case "discontinued-operations-in-both":
            case "discontinued-operations-in-the-year-only":
                File(
                    DocumentType.TwentyF,
                    "2026-03-20",
                    (discontinued, "2025-01-01", "2025-12-31", 40m)
                );
                if (shape == "discontinued-operations-in-both")
                    File(
                        DocumentType.SixK,
                        "2025-08-20",
                        (discontinued, "2025-01-01", "2025-06-30", 25m)
                    );
                break;
            case "per-share":
                foreach (var fact in _facts)
                    fact.Unit = "USD/shares";
                break;
            case "other-currency":
                year.Unit = "EUR";
                break;
            case "half-from-a-statement-table":
                foreach (var fact in _facts.Where(f => f.Form == DocumentType.SixK))
                    (fact.Form, fact.Source) = (
                        StatementTableForms.SixK,
                        FinancialFactSource.ReportedStatement
                    );
                break;
            case "negative":
                year.Value = 500m;
                break;
        }
        var reporting = Judge(discontinued);
        var half = FirstHalves(reporting, _facts)
            .First(f => f.FinancialConceptId == _revenue.Id && f.FiscalYear == 2025);

        var secondHalf = reporting.WorkOutSecondHalf(year, half, _facts, rejectNegative: true);

        if (expected == null)
        {
            secondHalf.Should().BeNull();
            return;
        }
        secondHalf.Value.Should().Be(expected);
        secondHalf.PeriodStart.Should().Be(new DateOnly(2025, 7, 1));
        secondHalf.PeriodEnd.Should().Be(new DateOnly(2025, 12, 31));
        secondHalf.FiscalPeriod.Should().Be(SecFiscalPeriod.H2);
        secondHalf.FiledDate.Should().Be(_facts.Max(f => f.FiledDate));
        secondHalf.Form.Should().BeNull();
    }

    private void FileYearAndHalves()
    {
        File(
            DocumentType.TwentyF,
            "2025-03-20",
            (_revenue, "2024-01-01", "2024-12-31", 1_000m),
            (_profit, "2024-01-01", "2024-12-31", 100m)
        );
        File(
            DocumentType.SixK,
            "2025-08-20",
            (_revenue, "2024-01-01", "2024-06-30", 480m),
            (_revenue, "2025-01-01", "2025-06-30", 520m),
            (_profit, "2024-01-01", "2024-06-30", 45m),
            (_profit, "2025-01-01", "2025-06-30", 60m)
        );
    }

    // One filing: figures filed on one form and day share its accession number.
    private void File(
        DocumentType form,
        string filed,
        params (FinancialConcept Concept, string Start, string End, decimal Value)[] figures
    )
    {
        foreach (var (concept, start, end, value) in figures)
            _facts.Add(
                new FinancialFact
                {
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = Day(start),
                    PeriodEnd = Day(end),
                    Value = value,
                    FiscalYear = Day(end).Year,
                    FiscalPeriod =
                        Day(end).DayNumber - Day(start).DayNumber > 300
                            ? SecFiscalPeriod.FullYear
                            : SecFiscalPeriod.Q2,
                    Form = form,
                    FiledDate = Day(filed),
                    AccessionNumber = $"{form.Value}-{filed}",
                }
            );
    }

    private HalfYearReporting Judge(params FinancialConcept[] others) =>
        HalfYearFilings.Judge(_facts, [_revenue, _profit, .. others], Forms);

    private static IEnumerable<FinancialFact> FirstHalves(
        HalfYearReporting reporting,
        IReadOnlyCollection<FinancialFact> facts
    ) => reporting.Read(facts).Where(f => f.FiscalPeriod == SecFiscalPeriod.H1);

    private static FinancialConcept Ifrs(string tag) =>
        new() { Taxonomy = FactTaxonomy.IfrsFull, Tag = tag };

    private static DateOnly Day(string text) =>
        DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
