using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Fiscal 2024 filed at 1,000 with quarters of 200, 250 and 250, and what later filings do to it. A row is
/// "period value filed form", a 10-K for a year and a 10-Q for the rest unless it says otherwise; rows of
/// one date and form are one filing, and a period ending in @ is stated under another tag. An answer ending in * is marked as first filed, and - is none.
/// </summary>
public class FirstFiledFourthQuarterTests
{
    private const string Quarters = "Q1 200 2024-05-08|Q2 250 2024-08-08|Q3 250 2024-11-07|";
    private const string Original = "FY24 1000 2025-02-20|";
    private const string Next = "FY25 1100 2026-02-20|";
    private const string AfterNext = "FY26 1200 2027-02-20|";

    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Revenue = Guid.NewGuid();
    private static readonly Guid OtherTag = Guid.NewGuid();

    private static readonly Dictionary<
        string,
        (string Start, string End, SecFiscalPeriod Period)
    > Periods = new()
    {
        ["Q1"] = ("2024-01-01", "2024-03-31", SecFiscalPeriod.Q1),
        ["Q2"] = ("2024-04-01", "2024-06-30", SecFiscalPeriod.Q2),
        ["Q3"] = ("2024-07-01", "2024-09-30", SecFiscalPeriod.Q3),
        ["Q4"] = ("2024-10-01", "2024-12-31", SecFiscalPeriod.Q4),
        ["9M"] = ("2024-01-01", "2024-09-30", SecFiscalPeriod.Q3),
        ["FY20"] = ("2020-01-01", "2020-12-31", SecFiscalPeriod.FullYear),
        ["FY23"] = ("2023-01-01", "2023-12-31", SecFiscalPeriod.FullYear),
        ["FY24"] = ("2024-01-01", "2024-12-31", SecFiscalPeriod.FullYear),
        ["FY24Jan"] = ("2024-02-01", "2025-01-31", SecFiscalPeriod.FullYear),
        ["FY25"] = ("2025-01-01", "2025-12-31", SecFiscalPeriod.FullYear),
        ["FY26"] = ("2026-01-01", "2026-12-31", SecFiscalPeriod.FullYear),
    };

    [Theory]
    [InlineData("never restated", Quarters + Original, "300", "300")]
    [InlineData("once", Quarters + Original + Next + "FY24 900 2026-02-20", "-", "300*")]
    [InlineData(
        "twice",
        Quarters + Original + Next + "FY24 900 2026-02-20|" + AfterNext + "FY24 850 2027-02-20",
        "-",
        "300*"
    )]
    // The report after the restating one repeats it, and the year still counts as restated.
    [InlineData(
        "once, then repeated",
        Quarters + Original + Next + "FY24 900 2026-02-20|" + AfterNext + "FY24 900 2027-02-20",
        "-",
        "300*"
    )]
    [InlineData(
        "restated and restated back",
        Quarters + Original + Next + "FY24 900 2026-02-20|" + AfterNext + "FY24 1000 2027-02-20",
        "-",
        "300*"
    )]
    [InlineData(
        "restated back, then repeated",
        Quarters
            + Original
            + Next
            + "FY24 900 2026-02-20|"
            + AfterNext
            + "FY24 1000 2027-02-20|FY24 1000 2028-02-20",
        "-",
        "300*"
    )]
    [InlineData(
        "the restating report states the quarters alike",
        Quarters
            + Original
            + Next
            + "FY24 900 2026-02-20|Q1 200 2026-02-20|Q2 250 2026-02-20|Q3 250 2026-02-20",
        "200",
        "200"
    )]
    [InlineData(
        "an amendment after the original",
        Quarters + Original + "FY24 950 2025-06-02 10-K/A",
        "-",
        "300*"
    )]
    // The 10-Qs after the amendment state the quarters alike, so they stand beside the amended year.
    [InlineData(
        "an amendment the next quarters follow",
        Quarters
            + Original
            + "FY24 950 2025-04-01 10-K/A|Q1 200 2025-05-08|Q2 250 2025-08-08|Q3 250 2025-11-07",
        "250",
        "250"
    )]
    [InlineData(
        "a quarter corrected before the original",
        Quarters + "Q1 210 2024-09-03 10-Q/A|" + Original + Next + "FY24 900 2026-02-20",
        "-",
        "-"
    )]
    // The third quarter's report recasts the nine months and leaves the first two quarters as filed.
    [InlineData(
        "nine months recast by the third quarter",
        Quarters + "9M 680 2024-11-07|" + Original + Next + "FY24 900 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "nine months that agree",
        Quarters + "9M 700 2024-11-07|" + Original + Next + "FY24 900 2026-02-20",
        "-",
        "300*"
    )]
    [InlineData(
        "original not on record",
        Quarters
            + Next
            + "FY24 900 2026-02-20|"
            + AfterNext
            + "FY24 850 2027-02-20|FY24 850 2028-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "only an amendment on record",
        Quarters
            + "FY24 950 2025-06-02 10-K/A|"
            + Next
            + "FY24 900 2026-02-20|"
            + AfterNext
            + "FY24 900 2027-02-20",
        "-",
        "-"
    )]
    // An earnings release states the year first and is no annual report.
    [InlineData(
        "a release before the original",
        Quarters + "FY24 990 2025-01-30 8-K|" + Original + Next + "FY24 900 2026-02-20",
        "-",
        "300*"
    )]
    [InlineData(
        "a quarter first filed after the original",
        "Q1 200 2024-05-08|Q2 250 2024-08-08|Q3 250 2025-11-07|"
            + Original
            + Next
            + "FY24 900 2026-02-20|"
            + AfterNext
            + "FY24 900 2027-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "a remainder below zero",
        Quarters
            + "FY24 650 2025-02-20|"
            + Next
            + "FY24 900 2026-02-20|"
            + AfterNext
            + "FY24 900 2027-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "the original recasts the year before",
        Quarters
            + "FY23 800 2024-02-20|FY23 700 2025-02-20|"
            + Original
            + Next
            + "FY24 900 2026-02-20|"
            + AfterNext
            + "FY24 900 2027-02-20",
        "-",
        "-"
    )]
    // Filed figures, in thousands: the 10-K of March 2025 moves 2023 from 16,868 to 15,142, so its 9,680
    // less the 7,526 of the earlier 10-Qs would mix two bases before anything restates 2024.
    [InlineData(
        "an original that recasts the year before, as filed",
        "FY23 16868 2024-04-15|Q1 2598 2024-05-21|Q2 2994 2024-08-14|Q3 1934 2024-11-14|"
            + "FY24 9680 2025-03-21|FY23 15142 2025-03-21|FY24 18 2026-03-03",
        "-",
        "-"
    )]
    // Even where the next 10-Qs state the quarters alike after that original.
    [InlineData(
        "the original recasts the year before and the quarters stand",
        Quarters
            + "FY23 800 2024-02-20|FY23 700 2025-02-20|"
            + Original
            + "Q1 200 2025-05-08|Q2 250 2025-08-08|Q3 250 2025-11-07|"
            + Next
            + "FY24 900 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "one quarter restated too",
        Quarters + Original + Next + "FY24 900 2026-02-20|Q1 180 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "two quarters restated too, then repeated",
        Quarters
            + Original
            + Next
            + "FY24 900 2026-02-20|Q1 180 2026-02-20|Q2 230 2026-02-20|"
            + AfterNext
            + "FY24 900 2027-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "three quarters restated after the year",
        Quarters
            + Original
            + Next
            + "FY24 900 2026-02-20|Q1 180 2026-05-08|Q2 230 2026-05-08|Q3 230 2026-05-08",
        "-",
        "-"
    )]
    [InlineData(
        "a stated fourth quarter",
        Quarters + Original + Next + "FY24 900 2026-02-20|Q4 200 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "within rounding",
        Quarters + Original + Next + "FY24 1001 2026-02-20",
        "301",
        "301"
    )]
    // Filed figures from here to the rounding case, moved to this calendar. A 10-Q/A filed with the 10-K
    // corrects two quarters.
    [InlineData(
        "quarters revised by the original's day",
        "Q1 154907 2024-05-04|Q2 166532 2024-08-07|Q3 166763 2024-11-07|"
            + "Q2 163107 2025-03-29 10-Q/A|Q3 162484 2025-03-29 10-Q/A|"
            + "FY24 687584 2025-03-29|FY24 588430 2026-03-11",
        "-",
        "-"
    )]
    [InlineData(
        "a nine-month figure that is not its quarters' sum",
        "Q1 100000 2024-05-14|Q2 87155 2024-08-15|Q3 161025 2024-11-14|9M 354180 2024-11-14|"
            + "FY24 526319 2025-01-16|FY24 346942 2026-01-22",
        "-",
        "-"
    )]
    [InlineData(
        "a year of another entity",
        "Q1 24124 2024-05-14|Q2 9875 2024-08-12|Q3 3426 2024-11-12|"
            + "FY24 525954 2025-03-30|FY24 40138 2026-03-30",
        "-",
        "-"
    )]
    [InlineData(
        "a year that changes sign",
        "Q1 11292 2024-05-07|Q2 16767 2024-08-29|Q3 18518 2024-11-14|"
            + "FY24 59444 2025-02-13|FY24 -946 2026-06-04",
        "-",
        "-"
    )]
    [InlineData(
        "quarters that add up within their printed millions",
        "Q1 119000000 2024-05-10|Q2 86000000 2024-08-08|Q3 80000000 2024-11-08|"
            + "9M 286000000 2024-11-08|FY24 505000000 2025-03-01|FY24 53612000 2026-03-06",
        "-",
        "220000000*"
    )]
    // Only annual reports restate a year; the release that differs from the year's own one does not.
    [InlineData(
        "a release alone differs",
        Quarters + "FY24 990 2025-01-30 8-K|" + Original,
        "-",
        "-"
    )]
    // The report states 2023 under a tag new to it, and no figure filed before under any tag agrees.
    [InlineData(
        "the original recasts the year before under a new tag",
        Quarters
            + "FY23@ 800 2024-02-20|FY23 700 2025-02-20|"
            + Original
            + Next
            + "FY24 900 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "the original repeats the year before under a new tag",
        Quarters
            + "FY23@ 800 2024-02-20|FY23 800 2025-02-20|"
            + Original
            + Next
            + "FY24 900 2026-02-20",
        "-",
        "300*"
    )]
    [InlineData(
        "the original recasts the year before under the old tag alone",
        Quarters
            + "FY23@ 800 2024-02-20|FY23@ 700 2025-02-20|"
            + Original
            + Next
            + "FY24 900 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "another tag recasts a part of the year before",
        Quarters
            + "FY23 800 2024-02-20|FY23 800 2025-02-20|FY23@ 500 2024-02-20|FY23@ 400 2025-02-20|"
            + Original
            + Next
            + "FY24 900 2026-02-20",
        "-",
        "300*"
    )]
    // A late filer's reports for 2024 and 2025, filed on one day: only one of them states no later year.
    [InlineData(
        "two years' reports on one day, the later year's first",
        Quarters
            + Next
            + "FY24 900 2026-02-20|FY24 1000 2026-02-20 10-K|"
            + AfterNext
            + "FY24 900 2027-02-20",
        "-",
        "300*"
    )]
    [InlineData(
        "two years' reports on one day, the year's own first",
        Quarters
            + "FY24 1000 2026-02-20 10-K|FY24 900 2026-02-20|"
            + Next
            + AfterNext
            + "FY24 900 2027-02-20",
        "-",
        "300*"
    )]
    [InlineData(
        "nine months restated over quarters that stay",
        Quarters + "9M 700 2024-11-07|" + Original + Next + "FY24 900 2026-02-20|9M 650 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "a year of the other sign than its nine months",
        "Q1 -200 2024-05-08|Q2 -250 2024-08-08|Q3 -250 2024-11-07|"
            + Original
            + Next
            + "FY24 900 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "ten times the largest quarter",
        "Q1 10 2024-05-08|Q2 10 2024-08-08|Q3 10 2024-11-07|"
            + "FY24 130 2025-02-20|FY24 120 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "just below ten times the largest quarter",
        "Q1 10 2024-05-08|Q2 10 2024-08-08|Q3 10 2024-11-07|"
            + "FY24 129 2025-02-20|FY24 120 2026-02-20",
        "-",
        "99*"
    )]
    [InlineData(
        "quarters of zero",
        "Q1 0 2024-05-08|Q2 0 2024-08-08|Q3 0 2024-11-07|"
            + Original
            + Next
            + "FY24 900 2026-02-20",
        "-",
        "-"
    )]
    // 1.3 million apart is within two tenths of a percent, and more than printed figures round.
    [InlineData(
        "nine months off by more than printed rounding",
        "Q1 200000000 2024-05-08|Q2 250000000 2024-08-08|Q3 250000000 2024-11-07|"
            + "9M 701300000 2024-11-07|FY24 1000000000 2025-02-20|FY24 900000000 2026-02-20",
        "-",
        "-"
    )]
    [InlineData(
        "quarters that add up within their printed tenths of millions",
        "Q1 200100000 2024-05-08|Q2 250200000 2024-08-08|Q3 250300000 2024-11-07|"
            + "9M 700700000 2024-11-07|FY24 1000000000 2025-02-20|FY24 900000000 2026-02-20",
        "-",
        "299400000*"
    )]
    // Filed figures: the first quarter in dollars, the rest in thousands.
    [InlineData(
        "quarters printed to different digits",
        "Q1 5849503 2024-05-08|Q2 5809000 2024-08-08|Q3 6250000 2024-11-07|"
            + "9M 17908000 2024-11-07|FY24 24299000 2025-02-20|FY24 24228000 2026-02-20",
        "-",
        "6390497*"
    )]
    // A year of other dates is another period: a filer that moved its year end restates nothing.
    [InlineData(
        "a new fiscal year end",
        Quarters + Original + "FY24Jan 900 2026-03-20",
        "300",
        "300"
    )]
    public void Append_ARestatedYear_GivesTheQuarterFirstFiledOnlyWhenAsked(
        string filings,
        string rows,
        string today,
        string asFirstFiled
    )
    {
        var stated = Read(rows);

        Answer(stated, asFirstFiled: false).Should().Be(today, filings);
        Answer(stated, asFirstFiled: true).Should().Be(asFirstFiled, filings);
    }

    [Fact]
    public void Append_ARestatedYear_NamesTheFiguresTheQuarterComesFrom()
    {
        var stated = Read(Quarters + Original + Next + "FY24 900 2026-02-20");

        var fourth = Append(stated, asFirstFiled: true).Single();

        fourth.WorkedOutFrom.Select(f => f.Value).Should().Equal(1_000m, 200m, 250m, 250m);
        fourth.FiledDate.Should().Be(new DateOnly(2025, 2, 20));
        fourth.PeriodStart.Should().Be(new DateOnly(2024, 10, 1));
        fourth.PeriodEnd.Should().Be(new DateOnly(2024, 12, 31));
        fourth.Restamped(2030, SecFiscalPeriod.Q4).AsFirstFiled.Should().BeTrue();
    }

    // The third quarter's report states nine months alone, so the row shown for it is worked out.
    [Fact]
    public void Append_AQuarterStatedOnlyInsideACumulativeFigure_SubtractsThatFigure()
    {
        var stated = Read(
            "Q1 200 2024-05-08|Q2 250 2024-08-08|9M 700 2024-11-07|"
                + Original
                + Next
                + "FY24 900 2026-02-20"
        );
        var third = Read("Q3 250 2024-11-07").Single();
        (third.Form, third.AccessionNumber) = (null, null);
        List<FinancialFact> shown = [.. Shown(stated), third];

        var fourth = DerivedFourthQuarter
            .Append(
                shown,
                rejectNegative: true,
                stated,
                firstFiled: FirstFiledReleaseChecks.ToLookUp
            )
            .Skip(shown.Count)
            .Single();

        fourth.AsFirstFiled.Should().BeTrue();
        fourth.Value.Should().Be(300m);
        fourth.WorkedOutFrom.Select(f => f.Value).Should().Equal(1_000m, 700m);
    }

    [Fact]
    public void Judge_TheTagStatesOtherQuartersThanThoseShown_SaysSo()
    {
        var stated = Read(Quarters + Original + Next + "FY24 900 2026-02-20");
        List<FiledFactVersion> versions = [.. stated.Select(f => new FiledFactVersion(f))];
        var year = versions[^1];
        List<FiledFactVersion> shown =
        [
            .. Read("Q1 200 2024-05-08|Q2 250 2024-08-08|Q3 100 2024-11-07")
                .Select(f => new FiledFactVersion(f)),
        ];

        FirstFiledFourthQuarter
            .Judge(year, shown, versions)
            .Outcome.Should()
            .Be(FirstFiledOutcome.QuartersNotStated);
        FirstFiledFourthQuarter
            .Judge(year, versions.Take(3).ToList(), versions)
            .Outcome.Should()
            .Be(FirstFiledOutcome.AsFirstFiled);
    }

    // Without accession numbers, figures of one day are one filing.
    [Theory]
    [InlineData(Original + Next + "FY24 900 2026-02-20", "300*")]
    [InlineData(Next + "FY24 900 2026-02-20|FY24 850 2027-02-20", "-")]
    public void Append_NoAccessionNumbers_TellsTheOriginalByItsDay(string years, string expected)
    {
        var stated = Read(Quarters + years);
        stated.ForEach(f => f.AccessionNumber = null);

        Answer(stated, asFirstFiled: true).Should().Be(expected);
    }

    // A fourth quarter worked out from the year filed on a day and the quarters as they stand now.
    [Theory]
    [InlineData("the original's figures", Quarters + Original, "2025-02-20", true)]
    [InlineData("a later report's year", Quarters + Original, "2026-02-20", false)]
    [InlineData(
        "no original on record",
        Quarters + "FY24 1000 2025-02-20 10-K/A|",
        "2025-02-20",
        false
    )]
    [InlineData(
        "an original that recasts the year before",
        Quarters + "FY23 800 2024-02-20|FY23 700 2025-02-20|" + Original,
        "2025-02-20",
        false
    )]
    [InlineData(
        "a quarter filed after the original",
        "Q1 200 2024-05-08|Q2 250 2024-08-08|Q3 250 2025-11-07|" + Original,
        "2025-02-20",
        false
    )]
    [InlineData(
        "a quarter restated since",
        Quarters + Original + "Q1 180 2026-02-20|",
        "2025-02-20",
        false
    )]
    public void AsFirstFiled_AWorkedOutQuarter_NeedsItsOwnReportsFigures(
        string filings,
        string rows,
        string yearFiled,
        bool expected
    )
    {
        var stated = Read(rows + "FY24 900 2026-02-20");
        var year = stated.Single(f =>
            f.FiscalPeriod == SecFiscalPeriod.FullYear
            && f.FiscalYear == 2024
            && f.FiledDate == DateOnly.Parse(yearFiled)
        );
        var quarters = Shown(stated)
            .Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear)
            .OrderBy(f => f.PeriodStart);
        var fourth = Fourth(2024, [year, .. quarters]);

        (FourthQuarterProof.AsFirstFiled(fourth, stated) != null).Should().Be(expected, filings);
    }

    [Fact]
    public void AsFirstFiled_AStatedQuarter_IsNone()
    {
        var stated = Read(Quarters + Original + "Q4 300 2025-02-20");

        FourthQuarterProof.AsFirstFiled(stated[^1], stated).Should().BeNull();
    }

    // A different unit, accounting basis or tag on the original states another measure, not this one.
    [Theory]
    [InlineData("unit")]
    [InlineData("basis")]
    [InlineData("tag")]
    public void Append_TheOriginalIsOfAnotherMeasure_AddsNothing(string difference)
    {
        var stated = Read(Quarters + Original + Next + "FY24 900 2026-02-20|" + AfterNext);
        var original = stated.Single(f => f.Value == 1_000m);
        if (difference == "unit")
            original.Unit = "CAD";
        else if (difference == "basis")
            original.Source = FinancialFactSource.ReportedStatement;
        else
            original.FinancialConceptId = Guid.NewGuid();
        stated.AddRange(Read("FY24 850 2027-02-20"));

        Answer(stated, asFirstFiled: true).Should().Be("-");
    }

    // The shown tag states the year only once restated; the old tag, which agrees on all four figures shown,
    // states it at 1,000 first.
    [Theory]
    [InlineData(false, "200")]
    [InlineData(true, "300*")]
    public void Append_AnotherTagShowsTheYearRestated_Decides(bool asFirstFiled, string expected)
    {
        var stated = Read(Quarters + Next + "FY24 900 2026-02-20");
        var old = Read(Quarters + Original + "FY24 900 2026-02-20");
        var oldTag = Guid.NewGuid();
        old.ForEach(f => f.FinancialConceptId = oldTag);
        stated.AddRange(old);

        Answer(stated, asFirstFiled).Should().Be(expected);
    }

    // Today's quarter comes from the shown tag and the one first filed from the old one. Whatever a release says of
    // the second, the first stays, and it is no quarter as first filed.
    [Theory]
    [InlineData("300", "1000")]
    [InlineData("310", "1000")]
    [InlineData(null, null)]
    public void Append_TodaysQuarterIsAnotherFigure_StaysWhateverTheReleaseStates(
        string quarter,
        string year
    )
    {
        var stated = Read(Quarters + Next + "FY24 900 2026-02-20");
        var old = Read(Quarters + Original + "FY24 900 2026-02-20");
        var oldTag = Guid.NewGuid();
        old.ForEach(f => f.FinancialConceptId = oldTag);
        stated.AddRange(old);
        var release = new ReleaseStatedRevenue
        {
            PeriodEnd = new(2024, 12, 31),
            Unit = stated[0].Unit,
            Quarter = quarter == null ? null : decimal.Parse(quarter),
            Year = year == null ? null : decimal.Parse(year),
        };
        var shown = Shown(stated);

        DerivedFourthQuarter
            .Append(
                shown,
                rejectNegative: true,
                stated,
                firstFiled: new FirstFiledReleaseChecks([release], showsUnchecked: true)
            )
            .Skip(shown.Count)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<FinancialFact>(f => f.Value == 200m && !f.AsFirstFiled);
    }

    // Filed figures, in thousands: a 10-K tags its year 30,290 under one tag, a slip of the 3,029 under
    // another, and the next 10-K corrects it. Nothing was restated, so today's quarter stands.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Append_TheOriginalAlsoStatesTheShownYear_ReadsNoRestatement(bool slipFirst)
    {
        const string quarters = "Q1 952 2024-05-13|Q2 844 2024-08-12|Q3 666 2024-11-10|";
        var slip = Read(quarters + "FY24 30290 2025-02-24|FY24 3029 2026-02-23");
        var right = Read(quarters + "FY24 3029 2025-02-24|FY24 3029 2026-02-23");
        var other = Guid.NewGuid();
        (slipFirst ? right : slip).ForEach(f => f.FinancialConceptId = other);
        List<FinancialFact> stated = slipFirst ? [.. slip, .. right] : [.. right, .. slip];

        Answer(stated, asFirstFiled: false).Should().Be("567");
        Answer(stated, asFirstFiled: true).Should().Be("567");
    }

    // The two reports carry one fiscal stamp each; the next year's, held apart, shows the earliest to be
    // a later year's report.
    [Fact]
    public void Read_TheNextYearHeldApart_StillKnowsALaterYearsReport()
    {
        var stated = Read(Quarters + "FY24 900 2026-02-20|FY24 850 2027-02-20|FY24 850 2028-02-20");
        var later = Read(Next);

        Append(stated, asFirstFiled: true).Single().AsFirstFiled.Should().BeTrue();
        DerivedFourthQuarter
            .Append(
                Shown(stated),
                true,
                stated,
                firstFiled: FirstFiledReleaseChecks.ToLookUp,
                laterReports: later
            )
            .Should()
            .HaveCount(4);
    }

    // 2024's quarter as first filed (1,000 less 700) against 2025's (1,100 less 800). The change stands
    // only where 2025's own report states 2024 at the 1,000 the earlier quarter comes from.
    [Theory]
    [InlineData(900, ChangeRefusal.FourthQuarterAsFirstFiled)]
    [InlineData(1000, null)]
    public void Against_OneEndAsFirstFiled_IsRefusedUnlessTheLaterReportStatesTheEarlierYearAlike(
        int stated2024,
        ChangeRefusal? expected
    )
    {
        var filed = Read(Quarters + Original + Next + $"FY24 {stated2024} 2026-02-20");
        var earlier = Fourth(2024, filed.Single(f => f.FiledDate == new DateOnly(2025, 2, 20)));
        var later = Fourth(2025, filed.Single(f => f.Value == 1_100m));
        earlier = earlier.MarkedAsFirstFiled();

        var refusals = new ChangeRefusals(
            [earlier, later],
            ComparableRevenueTotals.None,
            [],
            filed
        );

        refusals.Against(later, 1).Should().Be(expected);
        new ChangeRefusals([earlier, later], ComparableRevenueTotals.None, [])
            .Against(later, 1)
            .Should()
            .Be(ChangeRefusal.FourthQuarterAsFirstFiled);
    }

    // 2020's quarter as first filed against 2025's, which only a report stating both years compares.
    [Theory]
    [InlineData("", ChangeRefusal.FourthQuarterAsFirstFiled)]
    [InlineData("|FY20 500 2026-02-20", null)]
    public void Against_FiveYearsBack_IsRefusedUnlessOneReportStatesBothYears(
        string repeated,
        ChangeRefusal? expected
    )
    {
        var filed = Read("FY20 500 2021-02-20|FY25 1100 2026-02-20" + repeated);
        var earlier = Fourth(2020, filed[0]).MarkedAsFirstFiled();
        var later = Fourth(2025, filed[1]);

        var refusals = new ChangeRefusals(
            [earlier, later],
            ComparableRevenueTotals.None,
            [],
            filed
        );

        refusals.Against(later, 5).Should().Be(expected);
        refusals.Against(later, 1).Should().BeNull();
    }

    private static FinancialFact Fourth(int year, params FinancialFact[] from) =>
        new()
        {
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new(year, 10, 1),
            PeriodEnd = new(year, 12, 31),
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.Q4,
            Value = 300m,
            WorkedOutFrom = from,
        };

    private static string Answer(List<FinancialFact> stated, bool asFirstFiled) =>
        Append(stated, asFirstFiled) is [var fourth]
            ? fourth.Value.ToString("0.##", CultureInfo.InvariantCulture)
                + (fourth.AsFirstFiled ? "*" : "")
            : "-";

    private static List<FinancialFact> Append(List<FinancialFact> stated, bool asFirstFiled)
    {
        var shown = Shown(stated);
        return DerivedFourthQuarter
            .Append(
                shown,
                rejectNegative: true,
                stated,
                firstFiled: asFirstFiled ? FirstFiledReleaseChecks.ToLookUp : null
            )
            .Skip(shown.Count)
            .ToList();
    }

    // Each period of 2024 at its latest periodic version, as a reader picks it.
    private static List<FinancialFact> Shown(List<FinancialFact> stated) =>
        stated
            .Where(f =>
                f.FiscalYear == 2024
                && f.FinancialConceptId == Revenue
                && f.Unit == "USD"
                && f.PeriodEnd <= new DateOnly(2024, 12, 31)
                && !(
                    f.FiscalPeriod == SecFiscalPeriod.Q3
                    && f.PeriodStart == new DateOnly(2024, 1, 1)
                )
            )
            .GroupBy(f => f.FiscalPeriod)
            .Select(period => FilingVintage.Best(period.Select(f => new FiledFactVersion(f))).Fact)
            .ToList();

    private static List<FinancialFact> Read(string rows) =>
        rows.Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select(row =>
            {
                var parts = row.Split(' ');
                var (start, end, period) = Periods[parts[0].TrimEnd('@')];
                var form =
                    parts.Length > 3 ? parts[3]
                    : period == SecFiscalPeriod.FullYear ? "10-K"
                    : "10-Q";
                return new FinancialFact
                {
                    EquityIssuerId = Issuer,
                    FinancialConceptId = parts[0].EndsWith('@') ? OtherTag : Revenue,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = DateOnly.Parse(start),
                    PeriodEnd = DateOnly.Parse(end),
                    Value = decimal.Parse(parts[1], CultureInfo.InvariantCulture),
                    FiscalYear = DateOnly.Parse(start).Year,
                    FiscalPeriod = period,
                    // A fact of a 10-K filing carries that form, a quarter's too.
                    Form = FormOf(form, parts[2]),
                    FiledDate = DateOnly.Parse(parts[2]),
                    AccessionNumber = parts[2] + (parts.Length > 3 ? parts[3] : ""),
                };
            })
            .ToList();

    private static DocumentType FormOf(string form, string filed) =>
        form switch
        {
            "10-K/A" => DocumentType.TenKa,
            "10-Q/A" => DocumentType.TenQa,
            "8-K" => DocumentType.EightK,
            "10-Q" when !filed.EndsWith("-02-20") => DocumentType.TenQ,
            _ => DocumentType.TenK,
        };
}
