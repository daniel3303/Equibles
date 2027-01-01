using System.Globalization;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// One answer from every reader for a revenue tag beside a refused bank sum. The bank lines are Washington Federal's.
/// It tagged no revenue, so the revenue figures are made up.
/// </summary>
public sealed class RefusedBankRevenueReadersTests : IDisposable
{
    private const string Refused =
        "0001200836-11-000020 10-K 2011-11-18 2009-10-01 2010-09-30 2010 FY "
        + "NII=663560 NONII=120430 IE=269101 AFTER=214550 PROV2=179909";

    private const string FirstReport =
        "0001193125-10-261986 10-K 2010-11-16 2009-10-01 2010-09-30 2010 FY "
        + "NII=394459 NONII=120430 GROSS=663560 IE=269101 AFTER=214550 PROV2=179909";

    private const string Closing = " COST=131480 TAX=4372 NI=118653 PRETAX=123025 PROPERTY=-80475";

    private readonly EquiblesFinancialDbContext _db = NewDb();

    public void Dispose() => _db.Dispose();

    // The lines alone settle a tag: its amount, its size and its distance to a total do not. Every current reader agrees,
    // and the original reading leaves out only what the filing itself proves on its day to be no revenue.
    [Theory]
    // Each measure of a whole.
    [InlineData("REV=514889", 514889, 514889)]
    [InlineData("REV=783990", 783990, 783990)]
    [InlineData("NETREV=514889", 514889, 514889)]
    // The first-ranked tag holds a part and the next one the total.
    [InlineData("REV=50000 NETREV=514889", 514889, 514889)]
    // The name says net and the amount is before interest expense, so neither is proven.
    [InlineData("NETREV=783990", null, 783990)]
    // The total after the provision is another measure.
    [InlineData("REV=334980", null, null)]
    [InlineData("NETREV=334980", null, null)]
    // One line each, and less than any total.
    [InlineData("REV=394459", null, null)]
    [InlineData("REV=663560", null, null)]
    [InlineData("REV=120430", null, null)]
    [InlineData("REV=214550", null, null)]
    [InlineData("REV=50000", null, null)]
    // Nothing explains these.
    [InlineData("REV=350000", null, 350000)]
    [InlineData("REV=600000", null, 600000)]
    [InlineData("REV=900000", null, 900000)]
    // A thousand off, where no line states a precision.
    [InlineData("REV=514890", null, 514890)]
    public async Task ATagBesideARefusedSum_IsJudgedByItsOwnLines(
        string tagged,
        int? current,
        int? original
    )
    {
        await Seed($"{Refused} {tagged}");

        await ShouldShow(2010, "FY", current, original);
    }

    // The same tags where the whole filing closes on the net sum: that sum stands wherever the tag cannot.
    [Theory]
    [InlineData("REV=50000", 514889)]
    [InlineData("REV=334980", 514889)]
    [InlineData("REV=600000", 514889)]
    [InlineData("REV=514890", 514889)]
    [InlineData("NETREV=783990", 514889)]
    [InlineData("REV=783990", 783990)]
    public async Task ATagBesideAProvenSum_NeverTakesThatSumAway(string tagged, int current)
    {
        await Seed($"{Refused}{Closing} {tagged}");

        await ShouldShow(2010, "FY", current);
    }

    // Every line and the tag state their precision, so a thousand is rounding.
    [Theory]
    [InlineData("REV=514890@-3", 514890, 514890)]
    [InlineData("REV=514890", null, 514890)]
    [InlineData("REV=514900@-3", null, 514900)]
    [InlineData("REV=394460@-3", null, null)]
    public async Task ADifferenceOfRounding_NeedsEveryPrecisionStated(
        string tagged,
        int? current,
        int? original
    )
    {
        await Seed(
            "0001200836-11-000020 10-K 2011-11-18 2009-10-01 2010-09-30 2010 FY NII=663560@-3 "
                + $"NONII=120430@-3 IE=269101@-3 AFTER=214550@-3 PROV2=179909@-3 {tagged}"
        );

        await ShouldShow(2010, "FY", current, original);
    }

    // Another filing states a sound pair. The year keeps another tag, and still shows the sum.
    [Fact]
    public async Task ASoundPairInAnotherFiling_ShowsInAYearThatKeepsOtherTags()
    {
        await Seed(
            $"""
            {FirstReport}
            0000936528-11-000005 10-Q 2011-05-10 2010-01-01 2010-03-31 2010 Q2 REV=188094
            {Refused} REV=600000
            """
        );

        await ShouldShow(2010, "FY", 514889);
        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("| 2010 | Q2 | $188,094,000 |");
    }

    // The first report proves its total on another split of the two lines. Only a filing that says otherwise of that
    // measure takes it away, whatever another tag holds or repeats, and the total keeps its own filing.
    [Theory]
    [InlineData(" REV=600000", null, 514889)]
    [InlineData(" REV=50000", null, 514889)]
    [InlineData("", "REV=600000", 514889)]
    [InlineData("", "REV=514889", 514889)]
    [InlineData("", "NII=394459", 514889)]
    // One changed line takes the total away and proves no other. Both lines give the new one.
    [InlineData("", "NONII=140430", null)]
    [InlineData("", "NII=404459 NONII=120430 GROSS=673560 IE=269101", 524889)]
    public async Task AnEarlierProvenTotal_FallsOnlyToAnotherAmountOfItsMeasure(
        string laterTag,
        string thirdFiling,
        int? shown
    )
    {
        await Seed(
            $"""
            0001193125-10-261986 10-K 2010-11-16 2009-10-01 2010-09-30 2010 FY NII=384459 NONII=130430 GROSS=653560 IE=269101 AFTER=204550 PROV2=179909 REV=514889
            {Refused}{laterTag}
            {(
                thirdFiling == null
                    ? ""
                    : $"0000000001-12-000001 10-K 2012-11-21 2009-10-01 2010-09-30 2010 FY {thirdFiling}"
            )}
            """
        );

        await ShouldShow(2010, "FY", shown);
        if (shown == 514889)
            (await Facts().GetFinancialFact("BANK", "revenue"))
                .Should()
                .Contain("| 2010 | FY | $514,889,000 | USD | 10-K | 2010-11-16 |");
    }

    // The annual report tags the fourth quarter's interest income as net and no revenue for it. The tags of the other
    // periods cannot rebuild it unless each is a proven total of one measure and both lines leave exactly what the report
    // states, with or without a stated precision. A first quarter of 100 is its net sum and its gross interest alike, so
    // that tag proves neither.
    public static TheoryData<string, int, int, bool, int?> RefusedQuarters()
    {
        var cases = new TheoryData<string, int, int, bool, int?>();
        foreach (var precise in new[] { false, true })
        {
            foreach (var (measure, total) in new[] { ("before interest", 156), ("net", 136) })
            {
                cases.Add(measure, 18, 26, precise, total);
                foreach (var stated in new[] { 24, 25, 27, 28 })
                    cases.Add(measure, 18, stated, precise, null);
            }
            cases.Add("no lines", 18, 26, precise, null);
            cases.Add("net", 20, 26, precise, null);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(RefusedQuarters))]
    public async Task ARefusedQuarterWithoutATag_NeedsAProofOfItsOwn(
        string measure,
        int firstNoninterest,
        int statedNoninterest,
        bool precise,
        int? shown
    )
    {
        var at = precise ? "@0" : "";
        string Lines(int gross, int expense, int noninterest) =>
            (
                measure == "no lines"
                    ? ""
                    : $"GROSS={gross}{at} IE={expense}{at} NII={gross - expense}{at} NONII={noninterest}{at} "
            ) + $"REV={gross + noninterest - (measure == "before interest" ? 0 : expense)}{at}";
        await Seed(
            $"""
            0000000001-12-000001 10-Q 2012-05-08 2012-01-01 2012-03-31 2012 Q1 {Lines(
                100,
                20,
                firstNoninterest
            )}
            0000000001-12-000002 10-Q 2012-08-08 2012-04-01 2012-06-30 2012 Q2 {Lines(110, 20, 22)}
            0000000001-12-000003 10-Q 2012-11-08 2012-07-01 2012-09-30 2012 Q3 {Lines(120, 20, 24)}
            0000000001-13-000001 10-K 2013-02-25 2012-01-01 2012-12-31 2012 FY {Lines(
                460,
                80,
                firstNoninterest + 72
            )}
            0000000001-13-000001 10-K 2013-02-25 2012-10-01 2012-12-31 2012 Q4 NII=130{at} NONII={statedNoninterest}{at} IE=20{at} AFTER=105{at} PROV2=5{at}
            """
        );

        var row = $"${shown},000";
        var history = await Facts().GetFinancialFact("BANK", "revenue");
        var statement = await Statements().GetFinancialStatement("BANK", "income", 2012, "Q4");
        if (shown == null)
        {
            history.Should().NotContain("| 2012 | Q4 |");
            statement.Should().NotContain("| Revenue |");
            return;
        }
        history.Should().Contain($"| 2012 | Q4 | {row} (derived) |");
        statement.Should().Contain($"| Revenue | {row} |");
    }

    // A lender that never states noninterest income has no bank sum. Its interest tag can be wrong, and says nothing of
    // the revenue it tags or of the quarter its longer figures leave.
    [Theory]
    [InlineData("")]
    [InlineData(" REV=55")]
    public async Task ALenderWithoutNoninterestIncome_KeepsItsRevenue(string tagged)
    {
        await Seed(
            $"""
            0000000001-12-000001 10-Q 2012-05-10 2012-01-01 2012-03-31 2012 Q1 NII=30 REV=50
            0000000001-12-000002 10-Q 2012-08-02 2012-01-01 2012-06-30 2012 Q2 NII=62 REV=105
            0000000001-12-000002 10-Q 2012-08-02 2012-04-01 2012-06-30 2012 Q2 NII=39 IE=5 AFTER=27 PROV=7{tagged}
            """
        );

        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("| 2012 | Q2 | $55,000");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2012, "Q2"))
            .Should()
            .NotContain("does not confirm");
        (await Statements().GetFinancialStatement("BANK", "income", 2012, "Q2"))
            .Should()
            .Contain("| Revenue | $55,000 |");
    }

    // One quarter's tag cannot stand, so no fourth quarter comes from it, in the series or the statement.
    [Fact]
    public async Task AQuarterThatCannotStand_GivesNoFourthQuarter()
    {
        await Seed(
            """
            0000000001-12-000001 10-Q 2012-05-08 2012-01-01 2012-03-31 2012 Q1 REV=100
            0000000001-12-000002 10-Q 2012-08-08 2012-04-01 2012-06-30 2012 Q2 NII=110 NONII=22 IE=20 AFTER=85 PROV2=5 REV=170
            0000000001-12-000003 10-Q 2012-11-08 2012-07-01 2012-09-30 2012 Q3 REV=124
            0000000001-13-000001 10-K 2013-02-25 2012-01-01 2012-12-31 2012 FY REV=600
            """
        );

        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("| 2012 | FY | $600,000 |")
            .And.NotContain("| 2012 | Q2 |")
            .And.NotContain("| 2012 | Q4 |");
        (await Statements().GetFinancialStatement("BANK", "income", 2012, "Q4"))
            .Should()
            .NotContain("| Revenue |");
    }

    // QCR's quarterly report of 2024 tags its interest expense as an operating one and its revenue before that expense.
    // Its history is net, and the comparison shows the same figure, not the tag.
    [Fact]
    public async Task Compare_InterestExpenseUnderAnotherTag_StillShowsTheHistorysMeasure()
    {
        await Seed(
            """
            0001437749-13-002623 10-K 2013-03-11 2012-01-01 2012-12-31 2012 FY NII=57649.26 NONII=16621.295 IE=19726.613
            0001437749-14-003778 10-K 2014-03-10 2012-01-01 2012-12-31 2012 FY REV=93997.168 NII=57649.26 NONII=16621.295 IE=19726.613
            0001558370-24-011521 10-Q 2024-08-08 2024-04-01 2024-06-30 2024 Q2 FEE2=150635 NII=56163 NONII=30889 GROSS=119746 IEO=63583 AFTER=50667
            0001558370-25-010884 10-Q 2025-08-08 2024-04-01 2024-06-30 2024 Q2 NII=56163 NONII=30889 GROSS=119746 IEO=63583 AFTER=50667
            0001558370-25-007110 10-Q 2025-05-09 2025-01-01 2025-03-31 2025 Q1 NII=59986 NONII=16892 GROSS=116673 IEO=56687 AFTER=55752
            """
        );

        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("| 2024 | Q2 | $87,052,000 |");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2024, "Q2"))
            .Should()
            .Contain("$87,052,000")
            .And.NotContain("$150,635,000");
    }

    // The refusing filing stamps the same dates with its own year. The dates decide, not the label, and the year asked
    // for is not filled from another one.
    [Theory]
    [InlineData("fiscal")]
    [InlineData("calendar")]
    public async Task Compare_TheRefusalIsStampedWithAnotherYear_StillJudgesTheTag(string basis)
    {
        await Seed(
            $"""
            0000000001-10-000001 10-K 2010-11-16 2009-10-01 2010-09-30 2010 FY REV=600000
            {Refused.Replace("2010 FY", "2011 FY")}
            """
        );

        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2010, "FY", basis: basis))
            .Should()
            .Contain("BANK (the filing does not confirm its tagged figure is total revenue)")
            .And.NotContain("$600,000,000");
        (await Facts().GetFinancialFact("BANK", "revenue")).Should().NotContain("$600,000,000");
    }

    // Annual reports stamp a fourth quarter with the year. A comparison of the quarter reads it, and never the year
    // itself. The lines around the provision are no revenue for either.
    [Theory]
    [InlineData("Q4", "$105,000")]
    [InlineData("FY", "$420,000")]
    [InlineData("Q3", null)]
    public async Task Compare_AQuarterStampedWithItsYear_IsReadAsThatQuarterAlone(
        string period,
        string shown
    )
    {
        await Seed(
            """
            0000000001-13-000001 10-K 2013-02-25 2012-10-01 2012-12-31 2012 FY NII=80 NONII=25 IE=20 AFTER=70 PROV=10 REV=105
            0000000001-13-000001 10-K 2013-02-25 2012-01-01 2012-12-31 2012 FY NII=320 NONII=100 IE=80 AFTER=280 PROV=40 REV=420
            """
        );

        var answer = await Facts().CompareFinancialFact(["BANK"], "revenue", 2012, period);

        if (shown == null)
            answer.Should().NotContain("| BANK |");
        else
            answer.Should().Contain($"| BANK | Bank Bancorp | {shown} |");
    }

    // The same for a contract fee whose bank line another filing states under its own year.
    [Theory]
    [InlineData("NII=127554")]
    [InlineData("NONII=14530")]
    public async Task Compare_AFeesBankLineIsStampedWithAnotherYear_StillLeavesItOut(string line)
    {
        await Seed(
            $"""
            0000000001-21-000001 10-Q 2021-08-04 2021-04-01 2021-06-30 2021 Q2 FEE=9758
            0000000001-22-000001 10-Q 2022-08-04 2021-04-01 2021-06-30 2022 Q2 {line} AFTER=137810 COST=92624
            """
        );

        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2021, "Q2"))
            .Should()
            .Contain("BANK (the tagged figure does not cover total revenue)");
    }

    // The concept that names the tag itself reads it as filed.
    [Fact]
    public async Task TheTagsOwnConcept_StaysAsFiled()
    {
        await Seed($"{Refused} NETREV=600000");

        (await Facts().GetFinancialFact("BANK", "revenue")).Should().NotContain("$600,000,000");
        (await Facts().GetFinancialFact("BANK", "total-net-revenue"))
            .Should()
            .Contain("| 2010 | FY | $600,000,000 |");
    }

    // The answer says why: a part only where that is proven.
    [Theory]
    [InlineData("REV=50000", "does not cover total")]
    [InlineData("REV=663560", "does not cover total")]
    [InlineData("REV=334980", "not confirm")]
    [InlineData("REV=600000", "not confirm")]
    public async Task ATagLeftOut_IsCalledAPartOnlyWhereProven(string tagged, string reason)
    {
        await Seed($"{Refused} {tagged}");

        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("No revenue is shown for FY2010")
            .And.Contain(reason);
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2010, "FY"))
            .Should()
            .Contain("BANK (the ")
            .And.Contain(reason);
        (await Statements().GetFinancialStatement("BANK", "income", 2010, "FY"))
            .Should()
            .Contain("Revenue is left out although the filing tags some");
    }

    // The later filing's mistake refuses the period from its own day on.
    [Theory]
    [InlineData("2011-11-17", true)]
    [InlineData("2011-11-18", false)]
    public async Task AsOfADay_OnlyAFilingKnownByThenRefuses(string day, bool isShown)
    {
        await Seed(
            $"""
            0000000001-10-000001 10-K 2010-11-16 2009-10-01 2010-09-30 2010 FY REV=600000 NI=118653
            {Refused}
            """
        );

        (await Statements().GetFinancialStatement("BANK", "income", 2010, "FY", asOf: day))
            .Contains("| Revenue | $600,000,000 |")
            .Should()
            .Be(isShown);
    }

    // The quarter's own tag is a part. Nine months less six would give the same figure back.
    [Fact]
    public async Task AWithheldQuarter_IsNotWorkedOutAgain()
    {
        await Seed(
            """
            0000936528-11-000005 10-Q 2011-05-10 2009-10-01 2010-03-31 2010 Q2 REV=100000
            0000936528-11-000016 10-Q 2011-08-09 2009-10-01 2010-06-30 2010 Q3 REV=150000
            0000936528-11-000016 10-Q 2011-08-09 2010-04-01 2010-06-30 2010 Q3 NII=167371 NONII=5154 IE=68086 AFTER=78549 PROV2=20736 REV=50000
            """
        );

        (await Facts().GetFinancialFact("BANK", "revenue")).Should().NotContain("| 2010 | Q3 |");
        (await Statements().GetFinancialStatement("BANK", "income", 2010, "Q3"))
            .Should()
            .NotContain("| Revenue |");
    }

    // S&T's 10-K for 2012 tags the quarter's interest income as net. The next one repeats both amounts and shows it, so a
    // figure that is its own two lines added up is no proven total, in the comparison as in the history.
    [Fact]
    public async Task ARepeatThatProvesGrossInterest_IsReadByEveryReader()
    {
        await Seed(
            """
            0001193125-13-072185 10-K 2013-02-25 2012-01-01 2012-03-31 2012 Q1 NII=39140 NONII=12229 IE=5819 REV=51369
            0001193125-14-063033 10-K 2014-02-21 2012-01-01 2012-03-31 2012 Q1 NII=39140 NONII=12229 IE=5819 AFTER=24049 PROV2=9272
            """
        );

        await ShouldShow(2012, "Q1", null);
    }

    // The report stamps the year before into its own year. Leaving the year's tag out must not turn that year into it.
    [Theory]
    [InlineData("REV=600000", null, 600000)]
    [InlineData("REV=50000", null, null)]
    [InlineData("REV=514889", 514889, 514889)]
    public async Task AnOlderComparative_NeverTakesTheLabelOfARefusedYear(
        string tagged,
        int? current,
        int? original
    )
    {
        await Seed(
            $"""
            {Refused} {tagged}
            0001200836-11-000020 10-K 2011-11-18 2008-10-01 2009-09-30 2010 FY REV=400000
            """
        );

        await ShouldShow(2010, "FY", current, original);
    }

    // The tag that cannot stand is no measure to call the proven total a slice by.
    [Fact]
    public async Task AProvenTotal_IsNoSliceOfATagThatCannotStand()
    {
        await Seed(
            """
            0000000001-12-000001 10-Q 2012-05-08 2012-01-01 2012-03-31 2012 Q1 NII=100 NONII=25 IE=20 AFTER=70 PROV=10 REV=180 NETREV=105
            0000000001-13-000001 10-K 2013-02-25 2012-01-01 2012-12-31 2012 FY REV=720
            """
        );

        await ShouldShow(2012, "Q1", 105);
    }

    // The year is reported before interest expense, and so gets no net quarter in place of a tag left out.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestoredSum_NeverJoinsAYearBeforeInterestExpense(bool asOriginallyReported)
    {
        await Seed(
            """
            0000000001-12-000001 10-Q 2012-08-08 2012-04-01 2012-06-30 2012 Q2 NII=80 NONII=25
            0000000001-12-000002 10-Q 2012-09-08 2012-04-01 2012-06-30 2012 Q2 NII=100 NONII=25 IE=20 AFTER=70 PROV=10 REV=45
            0000000001-13-000001 10-K 2013-02-25 2012-01-01 2012-12-31 2012 FY NII=320 NONII=100 IE=80 REV=500
            """
        );

        (
            await Facts()
                .GetFinancialFact("BANK", "revenue", asOriginallyReported: asOriginallyReported)
        )
            .Should()
            .Contain("| 2012 | FY | $500,000 |")
            .And.NotContain("| 2012 | Q2 |");
    }

    private async Task ShouldShow(int year, string period, int? current)
    {
        var history = await Facts().GetFinancialFact("BANK", "revenue", maxResults: 200);
        var compared = await Facts().CompareFinancialFact(["BANK"], "revenue", year, period);
        var statement = await Statements().GetFinancialStatement("BANK", "income", year, period);

        Amount(history, $"| {year} | {period} | $").Should().Be(current, "the history shows it");
        Amount(compared, "| BANK | Bank Bancorp | $").Should().Be(current, "it is compared");
        Amount(statement, "| Revenue | $").Should().Be(current, "the statement shows it");
    }

    private async Task ShouldShow(int year, string period, int? current, int? original)
    {
        await ShouldShow(year, period, current);
        Amount(
                await Facts()
                    .GetFinancialFact(
                        "BANK",
                        "revenue",
                        maxResults: 200,
                        asOriginallyReported: true
                    ),
                $"| {year} | {period} | $"
            )
            .Should()
            .Be(original, "the original reading shows it");
    }

    // The amount after the marker, in thousands; null where the answer has no such row.
    private static int? Amount(string answer, string marker)
    {
        var at = answer.IndexOf(marker, StringComparison.Ordinal);
        return at < 0
            ? null
            : int.Parse(
                answer[(at + marker.Length)..].Split(' ')[0].Replace(",", "")[..^3],
                CultureInfo.InvariantCulture
            );
    }

    private async Task Seed(string rows)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BANK",
            Name: "Bank Bancorp",
            Cik: "0000936528"
        );
        _db.Add(issuer);
        foreach (var line in RecordedBankQuarters.Read(rows).GroupBy(f => f.Tag))
        {
            var concept = new FinancialConcept
            {
                Id = Guid.NewGuid(),
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = line.Key,
                Label = line.Key,
            };
            _db.Add(concept);
            foreach (var (_, fact) in line)
            {
                fact.EquityIssuerId = issuer.Id;
                fact.FinancialConceptId = concept.Id;
                _db.Add(fact);
            }
        }
        await _db.SaveChangesAsync();
    }

    private FinancialFactsTools Facts() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialFactsTools>.Instance
        );

    private FinancialStatementTools Statements() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance
        );

    private static EquiblesFinancialDbContext NewDb()
    {
        var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new ReportedStatementsTestModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }
}
