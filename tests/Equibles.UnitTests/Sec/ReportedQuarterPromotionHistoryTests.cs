using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class ReportedQuarterPromotionHistoryTests
{
    // SEC Company Facts files a filer's reported discrete fourth quarter under
    // fp=FY (NVDA through FY2020): the ~90-day duration shares the annual figure's
    // fiscal identity, so stamp-based grouping never surfaces it as a Q4 row. The
    // history promotion must add a Q4-stamped copy — keyed to the year of the
    // annual-span fact ending the same day — while the annual total itself, being
    // a ~365-day span, must never qualify.
    [Fact]
    public void WithPromotedFourthQuarters_ReportedQ4UnderFullYearStamp_AddsQ4Copy()
    {
        var facts = new List<FinancialFact>
        {
            MakeFullYearFlow(2018, 2_911m, new DateOnly(2017, 10, 30), new DateOnly(2018, 1, 28)),
            MakeFullYearFlow(2018, 9_714m, new DateOnly(2017, 1, 30), new DateOnly(2018, 1, 28)),
        };

        var result = ReportedQuarterPromotion.WithPromotedFourthQuarters(facts);

        result.Should().HaveCount(3, "one Q4 copy joins the two original rows");
        var promoted = result.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4);
        promoted.Value.Should().Be(2_911m, "the promoted value is the quarter's, never the year's");
        promoted.FiscalYear.Should().Be(2018);
        promoted.Form.Should().Be(DocumentType.TenK, "the copy keeps the source filing's form");
        facts.Should().HaveCount(2, "the input list is never mutated");
    }

    // Comparative re-filings re-stamp the same discrete quarter under the filing's
    // later fiscal year. The promoted copy must take its year from the annual
    // anchor's smallest stamp — the original filing — so the row lands under the
    // year the quarter belongs to.
    [Fact]
    public void WithPromotedFourthQuarters_ComparativeReStampedVintage_UsesTheAnchorYear()
    {
        var facts = new List<FinancialFact>
        {
            // The FY2019 10-K re-reports FY2018's Q4 and annual under stamp 2019.
            MakeFullYearFlow(2019, 2_911m, new DateOnly(2017, 10, 30), new DateOnly(2018, 1, 28)),
            MakeFullYearFlow(2019, 9_714m, new DateOnly(2017, 1, 30), new DateOnly(2018, 1, 28)),
            // The original FY2018 10-K.
            MakeFullYearFlow(2018, 9_714m, new DateOnly(2017, 1, 30), new DateOnly(2018, 1, 28)),
        };

        var result = ReportedQuarterPromotion.WithPromotedFourthQuarters(facts);

        var promoted = result.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4);
        promoted
            .FiscalYear.Should()
            .Be(2018, "the smallest annual stamp is the original filing's own year");
    }

    // A fiscal-year-change transition "year" spans roughly a quarter with no
    // annual-span fact ending the same day. Without an anchor there is nothing to
    // promote — the stub keeps its annual identity rather than posing as Q4.
    [Fact]
    public void WithPromotedFourthQuarters_TransitionStubWithoutAnnualAnchor_PromotesNothing()
    {
        var facts = new List<FinancialFact>
        {
            MakeFullYearFlow(2024, 90m, new DateOnly(2024, 10, 1), new DateOnly(2024, 12, 31)),
        };

        var result = ReportedQuarterPromotion.WithPromotedFourthQuarters(facts);

        result.Should().BeSameAs(facts, "with nothing to promote the input is returned as-is");
    }

    // Annual-span rows alone can never produce a Q4: a full-year total must never
    // masquerade as a quarter.
    [Fact]
    public void WithPromotedFourthQuarters_AnnualSpansOnly_PromotesNothing()
    {
        var facts = new List<FinancialFact>
        {
            MakeFullYearFlow(2023, 380m, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31)),
            MakeFullYearFlow(2024, 400m, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)),
        };

        var result = ReportedQuarterPromotion.WithPromotedFourthQuarters(facts);

        result
            .Should()
            .OnlyContain(
                f => f.FiscalPeriod == SecFiscalPeriod.FullYear,
                "no Q4 row may appear without a reported quarter-span duration"
            );
    }

    [Fact]
    public void WithPromotedFourthQuarters_MultiYearDurationIsNotAnAnnualAnchor()
    {
        var periodEnd = new DateOnly(2025, 12, 31);
        var facts = new List<FinancialFact>
        {
            MakeFullYearFlow(2025, 25m, new DateOnly(2025, 10, 1), periodEnd),
            MakeFullYearFlow(2025, 999m, new DateOnly(2020, 1, 1), periodEnd),
        };

        var result = ReportedQuarterPromotion.WithPromotedFourthQuarters(facts);

        result.Should().BeSameAs(facts, "an inception-to-date fact cannot authenticate Q4");
    }

    // Steelcase's own 10-K files the fourth quarter of fiscal 2019 as one: 912.4M. The 10-K for fiscal
    // 2021 gives the same dates 946.2M, the next year's fourth quarter. A quarter stamped with its year
    // alone, as most 10-Ks file it, still gives way to the later report that restates it.
    [Theory]
    [InlineData(SecFiscalPeriod.Q4, true, false)]
    [InlineData(SecFiscalPeriod.Q4, false, true)]
    [InlineData(SecFiscalPeriod.FullYear, true, true)]
    public void WithPromotedFourthQuarters_FiledAsTheYearsFourthQuarter_StandsWhereYearsComeFromReports(
        SecFiscalPeriod filedAs,
        bool yearsFromReports,
        bool laterReportJoins
    )
    {
        var (start, end) = (new DateOnly(2018, 11, 24), new DateOnly(2019, 2, 22));
        List<FinancialFact> facts =
        [
            MakeFullYearFlow(2019, 3_443.2m, new DateOnly(2018, 2, 24), end),
            MakeFullYearFlow(2019, 912.4m, start, end).Restamped(2019, filedAs),
            MakeFullYearFlow(2021, 946.2m, start, end),
        ];

        FourthQuarters(facts, yearsFromReports)
            .Should()
            .Equal(laterReportJoins ? [912.4m, 946.2m] : [912.4m]);
    }

    // A filed fourth quarter under another year's label, as a later report's comparative carries. It stands
    // where any filing but a quarterly report states that very year as its latest, however late it is filed: a
    // current report counts here, unlike for a worked-out quarter (LateYearFourthQuarterTests). A filing whose
    // latest year is another one does not count, whatever its form. The year's own label stands at any rate,
    // and so does any quarter at a company with a recorded year end.
    [Theory]
    [InlineData("TenK", 2018, 600, 2019, true, true)]
    [InlineData("TenKa", 2018, 600, 2019, true, true)]
    [InlineData("TwentyF", 2018, 30, 2019, true, true)]
    [InlineData("EightK", 2018, 30, 2019, true, true)]
    [InlineData("SixK", 2018, 30, 2019, true, true)]
    [InlineData("TenQ", 2018, 30, 2019, true, false)]
    [InlineData("TenQa", 2018, 30, 2019, true, false)]
    [InlineData("TenK", 2019, 30, 2019, true, false)]
    [InlineData("TenKa", 2019, 30, 2019, true, false)]
    [InlineData("EightK", 2019, 30, 2019, true, false)]
    [InlineData("SixK", 2019, 30, 2019, true, false)]
    [InlineData("TenK", 2019, 30, 2018, true, true)]
    [InlineData("TenQ", 2018, 30, 2018, true, true)]
    [InlineData("TenK", 2019, 30, 2019, false, true)]
    public void WithPromotedFourthQuarters_FiledQuarterUnderAnotherYearsLabel_NeedsAFilingOnTheYear(
        string form,
        int filingReportsOn,
        int filedAfterDays,
        int quarterLabel,
        bool yearsFromReports,
        bool shown
    )
    {
        var yearEnd = new DateOnly(2018, 12, 31);
        FinancialFact FiledTogether(FinancialFact fact)
        {
            fact.Form = DocumentType.FromValue(form);
            fact.FiledDate = new DateOnly(filingReportsOn, 12, 31).AddDays(filedAfterDays);
            fact.AccessionNumber = "0000000000-20-000007";
            return fact;
        }
        List<FinancialFact> facts =
        [
            FiledTogether(MakeFullYearFlow(2018, 400m, new DateOnly(2018, 1, 1), yearEnd)),
            FiledTogether(
                MakeFullYearFlow(
                    filingReportsOn,
                    500m,
                    new DateOnly(filingReportsOn, 1, 1),
                    new DateOnly(filingReportsOn, 12, 31)
                )
            ),
            MakeFullYearFlow(quarterLabel, 100m, new DateOnly(2018, 10, 1), yearEnd),
        ];

        FourthQuarters(facts, yearsFromReports).Should().Equal(shown ? [100m] : []);
    }

    private static List<decimal> FourthQuarters(List<FinancialFact> facts, bool yearsFromReports) =>
        [
            .. ReportedQuarterPromotion
                .WithPromotedFourthQuarters(facts, yearsFromReports)
                .Where(fact => fact.FiscalPeriod == SecFiscalPeriod.Q4)
                .Select(fact => fact.Value),
        ];

    private static FinancialFact MakeFullYearFlow(
        int fiscalYear,
        decimal value,
        DateOnly periodStart,
        DateOnly periodEnd
    ) =>
        new()
        {
            EquityIssuerId = Guid.NewGuid(),
            FinancialConceptId = Guid.NewGuid(),
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            Value = value,
            FiscalYear = fiscalYear,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TenK,
            FiledDate = periodEnd.AddDays(30),
            AccessionNumber = "0000000000-24-000001",
        };
}
