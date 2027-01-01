using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class LateYearFourthQuarterTests
{
    // Fiscal 2018 less three quarters, one of them under the next year's label. The worked-out fourth is held
    // back where nothing but a quarterly report states 2018 as its latest year: a filing on 2019 that repeats
    // 2018 is none, whatever its form. Any other filing on 2018 releases it, an amended one, a late one and one
    // the series does not show included, and so do three quarters under the year's own label.
    [Theory]
    [InlineData(null, 2018, 2019, 1)]
    [InlineData("TenQ", 2018, 2019, 1)]
    [InlineData("TenQa", 2018, 2019, 1)]
    [InlineData("TenK", 2018, 2019, 0)]
    [InlineData("TenKa", 2018, 2019, 0)]
    [InlineData("TwentyF", 2018, 2019, 0)]
    [InlineData("FortyF", 2018, 2019, 0)]
    [InlineData("EightK", 2018, 2019, 0)]
    [InlineData("EightKa", 2018, 2019, 0)]
    [InlineData("SixK", 2018, 2019, 0)]
    [InlineData("SixKa", 2018, 2019, 0)]
    [InlineData("TenK", 2019, 2019, 1)]
    [InlineData("TenKa", 2019, 2019, 1)]
    [InlineData("EightK", 2019, 2019, 1)]
    [InlineData("SixK", 2019, 2019, 1)]
    [InlineData(null, 2018, 2018, 0)]
    [InlineData("TenQ", 2018, 2018, 0)]
    public void Withheld_WorkedOutQuarter_OnlyInAYearNoFilingButAQuarterlyReportIsOn(
        string formOfAnotherFiling,
        int latestYearOfAnotherFiling,
        int thirdQuarterLabel,
        int withheld
    )
    {
        const string reportOn2019 = "0000000000-20-000001";
        List<FinancialFact> shown =
        [
            Fact(2018, SecFiscalPeriod.FullYear, 1, 12, 400m, 420, accession: reportOn2019),
            Fact(2018, SecFiscalPeriod.Q1, 1, 3, 90m, 40),
            Fact(2018, SecFiscalPeriod.Q2, 4, 6, 95m, 40),
            Fact(2018, SecFiscalPeriod.Q3, 7, 9, 105m, 400, thirdQuarterLabel),
            Fact(2019, SecFiscalPeriod.FullYear, 1, 12, 500m, 55, accession: reportOn2019),
        ];
        List<FinancialFact> stated = [.. shown];
        if (formOfAnotherFiling != null)
            foreach (var year in new HashSet<int> { 2018, latestYearOfAnotherFiling })
            {
                var other = Fact(
                    year,
                    SecFiscalPeriod.FullYear,
                    1,
                    12,
                    year == 2018 ? 400m : 500m,
                    410,
                    accession: "0000000000-20-000002"
                );
                other.Form = DocumentType.FromValue(formOfAnotherFiling);
                stated.Add(other);
            }
        var line = DerivedFourthQuarter.Append(shown, rejectNegative: false);

        var held = LateYearFourthQuarter.Withheld(line, stated);

        line[^1].Value.Should().Be(110m);
        held.Should().HaveCount(withheld);
        held.Should().BeSubsetOf([line[^1]]);
    }

    // Worked-out fourth quarters of four companies, each of a year the named 8-K was the first filing to state. The
    // quarters, years and filings are recorded ones. WPX's filings state two amounts for the year's cash flow, so
    // none is given. The rule reads the dates, labels and forms of what a quarter is worked out from, never the
    // amounts, so the first three quarters carry none either.
    [Theory]
    [InlineData(
        "WPX Energy operating income",
        2011,
        -298_000_000,
        -142_000_000d,
        WpxReport,
        "2012-05-15"
    )]
    [InlineData("WPX Energy operating cash flow", 2011, 319_000_000, null, WpxReport, "2012-05-15")]
    [InlineData(
        "WPX Energy capital expenditure",
        2011,
        484_000_000,
        1_572_000_000d,
        WpxReport,
        "2012-05-15"
    )]
    [InlineData("WPX Energy basic EPS", 2011, -1.71, -1.53, WpxReport, "2012-05-15")]
    [InlineData("WPX Energy diluted EPS", 2011, -1.71, -1.53, WpxReport, "2012-05-15")]
    [InlineData(
        "Mylan operating income",
        2014,
        392_500_000,
        1_352_600_000d,
        MylanReport,
        "2015-06-11"
    )]
    [InlineData(
        "Mylan operating cash flow",
        2014,
        126_600_000,
        1_014_800_000d,
        MylanReport,
        "2015-06-11"
    )]
    [InlineData(
        "Mylan capital expenditure",
        2014,
        105_000_000,
        325_300_000d,
        MylanReport,
        "2015-06-11"
    )]
    [InlineData(
        "C&J Energy operating cash flow",
        2014,
        69_159_000,
        181_837_000d,
        CjReport,
        "2015-07-15"
    )]
    [InlineData(
        "C&J Energy capital expenditure",
        2014,
        85_219_000,
        307_598_000d,
        CjReport,
        "2015-07-15"
    )]
    [InlineData(
        "Cloud Peak operating cash flow",
        2013,
        35_825_000,
        180_740_000d,
        CloudPeakReport,
        "2014-02-25"
    )]
    [InlineData(
        "Cloud Peak capital expenditure",
        2013,
        11_015_000,
        46_780_000d,
        CloudPeakReport,
        "2014-02-25"
    )]
    public void Withheld_RecordedWorkedOutQuarter_StaysWhereACurrentReportStatesItsYear(
        string figure,
        int year,
        double value,
        double? yearValue,
        string accession,
        string filed
    )
    {
        var amount = (decimal)(yearValue ?? 0);
        FinancialFact YearOn(DocumentType form)
        {
            var fact = Fact(year, SecFiscalPeriod.FullYear, 1, 12, amount, 0, accession: accession);
            fact.Form = form;
            fact.FiledDate = DateOnly.Parse(filed, CultureInfo.InvariantCulture);
            return fact;
        }
        const string nextAnnualReport = "0000000000-20-000001";
        var full = Fact(
            year,
            SecFiscalPeriod.FullYear,
            1,
            12,
            amount,
            420,
            accession: nextAnnualReport
        );
        List<FinancialFact> quarters =
        [
            Fact(year, SecFiscalPeriod.Q1, 1, 3, 0m, 40),
            Fact(year, SecFiscalPeriod.Q2, 4, 6, 0m, 40),
            Fact(year, SecFiscalPeriod.Q3, 7, 9, 0m, 400, label: year + 1),
        ];
        List<FinancialFact> stated =
        [
            full,
            Fact(year + 1, SecFiscalPeriod.FullYear, 1, 12, 0m, 55, accession: nextAnnualReport),
            .. quarters,
        ];
        var fourth = new FinancialFact
        {
            FinancialConceptId = Concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(year, 10, 1),
            PeriodEnd = full.PeriodEnd,
            Value = (decimal)value,
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.Q4,
            WorkedOutFrom = [full, .. quarters],
        };

        LateYearFourthQuarter
            .Withheld([fourth], [.. stated, YearOn(DocumentType.EightK)])
            .Should()
            .BeEmpty(figure);
        LateYearFourthQuarter
            .Withheld([fourth], [.. stated, YearOn(DocumentType.TenQ)])
            .Should()
            .Equal([fourth], figure);
    }

    private const string WpxReport = "0001193125-12-235045";
    private const string MylanReport = "0001623613-15-000020";
    private const string CjReport = "0001193125-15-253703";
    private const string CloudPeakReport = "0001104659-14-013223";

    private static readonly Guid Concept = Guid.NewGuid();

    private static FinancialFact Fact(
        int year,
        SecFiscalPeriod period,
        int firstMonth,
        int lastMonth,
        decimal value,
        int filedAfterDays,
        int? label = null,
        string accession = null
    )
    {
        var end = new DateOnly(year, lastMonth, DateTime.DaysInMonth(year, lastMonth));
        return new FinancialFact
        {
            FinancialConceptId = Concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(year, firstMonth, 1),
            PeriodEnd = end,
            Value = value,
            FiscalYear = label ?? year,
            FiscalPeriod = period,
            Form = period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
            FiledDate = end.AddDays(filedAfterDays),
            AccessionNumber = accession ?? $"0000000000-19-{firstMonth:000000}",
        };
    }
}
