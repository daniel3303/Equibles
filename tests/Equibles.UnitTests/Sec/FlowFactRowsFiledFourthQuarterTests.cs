using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The fourth quarter a series shows for a year known from a later annual report's comparative, at a company
/// whose own annual reports place its fiscal years.
/// </summary>
public class FlowFactRowsFiledFourthQuarterTests
{
    private const string LaterAnnualReport = "0000000000-20-000001";
    private static readonly Guid Concept = Guid.NewGuid();

    // Fourth quarters the next year's 10-K files beside its own. Only a filing that is neither an annual nor a
    // quarterly report, here a current report, states the year as its latest. Neos and Landmark also have the quarter
    // on its first basis, under the year's own label: the 10-K's recast figure is the one shown, so the quarters
    // add up to the recast year. The years' own amounts play no part, so they are placeholders.
    [Theory]
    [InlineData("WPX Energy revenue", 2011, "0001193125-13-084857", 970_000_000, null)]
    [InlineData("WPX Energy net income", 2011, "0001193125-13-084857", -338_000_000, null)]
    [InlineData("Cloud Peak Energy diluted EPS", 2013, "0001104659-15-011392", 0.23, null)]
    [InlineData("Neos Therapeutics revenue", 2017, "0001047469-19-001344", 9_222_000, 7_787_000)]
    [InlineData(
        "Landmark Infrastructure revenue",
        2014,
        "0001558370-16-003212",
        5_885_202,
        4_776_505
    )]
    [InlineData("Hi-Crush revenue", 2013, "0001549848-16-000101", 63_975_000, null)]
    [InlineData("Hi-Crush gross profit", 2013, "0001549848-16-000101", 26_704_000, null)]
    [InlineData("Hi-Crush operating income", 2013, "0001549848-16-000101", 20_883_000, null)]
    [InlineData("Hi-Crush net income", 2013, "0001549848-16-000101", 19_513_000, null)]
    public void Pick_QuarterFiledInALaterAnnualReport_ShowsThatReportsFigure(
        string figure,
        int year,
        string accession,
        double filed,
        int? firstBasis
    )
    {
        List<FinancialFact> facts =
        [
            Fact(year, 1, 12, 1m, accession, SecFiscalPeriod.FullYear, year),
            Fact(year + 1, 1, 12, 1m, accession, SecFiscalPeriod.FullYear, year + 1),
            Fact(year, 10, 12, (decimal)filed, accession, SecFiscalPeriod.FullYear, year + 1),
            CurrentReport(Fact(year, 1, 12, 1m, "current", SecFiscalPeriod.FullYear, year)),
        ];
        if (firstBasis is { } first)
            facts.Add(
                CurrentReport(Fact(year, 10, 12, first, "current", SecFiscalPeriod.FullYear, year))
            );

        var fourth = FlowFactRows
            .Pick(facts, Priority, false, null, yearsFromReports: true)
            .Single(fact => fact.FiscalPeriod == SecFiscalPeriod.Q4);

        fourth.Value.Should().Be((decimal)filed, figure);
        fourth.AccessionNumber.Should().Be(accession);
        fourth.FiscalYear.Should().Be(year);

        static FinancialFact CurrentReport(FinancialFact fact)
        {
            fact.Form = DocumentType.EightK;
            fact.FiledDate = fact.PeriodEnd.AddDays(60);
            return fact;
        }
    }

    // Fiscal 2018 is 400 and its first three quarters 290, the third under the next year's label, so the year less
    // them is 110; the 10-K for 2019 files the fourth as 112. Any filing on 2018 but a quarterly report lets the
    // filed figure stand, and the worked-out one where none is filed. Without such a filing neither shows.
    [Theory]
    [InlineData(null, true, null)]
    [InlineData(null, false, null)]
    [InlineData("EightK", true, 112)]
    [InlineData("EightK", false, 110)]
    [InlineData("SixK", true, 112)]
    [InlineData("SixK", false, 110)]
    [InlineData("TenK", true, 112)]
    [InlineData("TenK", false, 110)]
    [InlineData("TenKa", true, 112)]
    [InlineData("TenKa", false, 110)]
    [InlineData("TenQ", true, null)]
    [InlineData("TenQ", false, null)]
    [InlineData("TenQa", true, null)]
    [InlineData("TenQa", false, null)]
    public void PickWithDerivedQuarters_FilingOnTheYear_ReleasesTheFiledOrWorkedOutQuarter(
        string formOnTheYear,
        bool quarterIsFiled,
        int? shown
    )
    {
        List<FinancialFact> facts =
        [
            Fact(2018, 1, 12, 400m, LaterAnnualReport, SecFiscalPeriod.FullYear, 2018),
            Fact(2019, 1, 12, 500m, LaterAnnualReport, SecFiscalPeriod.FullYear, 2019),
            Fact(2018, 1, 3, 90m, "first", SecFiscalPeriod.Q1, 2018),
            Fact(2018, 4, 6, 95m, "second", SecFiscalPeriod.Q2, 2018),
            Fact(2018, 7, 9, 105m, "third", SecFiscalPeriod.Q3, 2019),
        ];
        if (formOnTheYear != null)
        {
            var onTheYear = Fact(2018, 1, 12, 400m, "on the year", SecFiscalPeriod.FullYear, 2018);
            onTheYear.Form = DocumentType.FromValue(formOnTheYear);
            facts.Add(onTheYear);
        }
        if (quarterIsFiled)
            facts.Add(Fact(2018, 10, 12, 112m, LaterAnnualReport, SecFiscalPeriod.FullYear, 2019));
        var derived = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);

        var fourths = FlowFactRows
            .PickWithDerivedQuarters(
                facts,
                Priority,
                true,
                ComparableRevenueTotals.None,
                facts,
                derived,
                null,
                yearsFromReports: true
            )
            .FindAll(fact => fact.FiscalPeriod == SecFiscalPeriod.Q4);

        fourths.Select(fact => fact.Value).Should().Equal(shown is { } value ? [value] : []);
        fourths.Should().OnlyContain(fact => derived.Contains(fact) != quarterIsFiled);
    }

    private static readonly Dictionary<Guid, int> Priority = new() { [Concept] = 0 };

    private static FinancialFact Fact(
        int year,
        int firstMonth,
        int lastMonth,
        decimal value,
        string accession,
        SecFiscalPeriod period,
        int label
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
            FiscalYear = label,
            FiscalPeriod = period,
            Form = period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
            FiledDate = new DateOnly(label, lastMonth, 1).AddDays(90),
            AccessionNumber = accession,
        };
    }
}
