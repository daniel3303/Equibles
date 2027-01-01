using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class LateYearFourthQuarterTests
{
    // Fiscal 2018 less three quarters, one of them under the next year's label. The worked-out fourth is held
    // back where no annual report states 2018 as its latest year: a quarterly or current report that does is no
    // substitute, though it can release a filed quarter (ReportedQuarterPromotionHistoryTests), and neither is an
    // annual report on 2019. Any annual report on 2018 releases it, an amended one, a late one and one the series
    // does not show included, and so do three quarters under the year's own label.
    [Theory]
    [InlineData(null, 2018, 2019, 1)]
    [InlineData("TenQ", 2018, 2019, 1)]
    [InlineData("TenQa", 2018, 2019, 1)]
    [InlineData("EightK", 2018, 2019, 1)]
    [InlineData("SixK", 2018, 2019, 1)]
    [InlineData("Other", 2018, 2019, 1)]
    [InlineData("TenK", 2018, 2019, 0)]
    [InlineData("TenKa", 2018, 2019, 0)]
    [InlineData("TwentyF", 2018, 2019, 0)]
    [InlineData("FortyF", 2018, 2019, 0)]
    [InlineData("TenK", 2019, 2019, 1)]
    [InlineData("TenKa", 2019, 2019, 1)]
    [InlineData(null, 2018, 2018, 0)]
    [InlineData("EightK", 2018, 2018, 0)]
    public void Withheld_WorkedOutQuarter_OnlyInAYearNoAnnualReportStatesAsItsOwn(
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
