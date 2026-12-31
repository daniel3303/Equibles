using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A bank's fourth quarter where its filings date the year and its quarters a day apart: only another filing's same two
/// lines on exact dates may prove it.
/// </summary>
public class BankPeriodFourthQuarterTests
{
    // Invented, in thousands. The later annual report starts the year on December 31.
    private const string YearApart = """
        q1 10-Q 2011-05-05 2011-01-01 2011-03-31 2011 Q1 NII=100 NONII=40 GROSS=130 IE=30 AFTER=90 PROV=10
        q2 10-Q 2011-08-05 2011-04-01 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10
        q3 10-Q 2011-11-04 2011-07-01 2011-09-30 2011 Q3 NII=120 NONII=45 GROSS=150 IE=30 AFTER=110 PROV=10
        q3 10-Q 2011-11-04 2011-01-01 2011-09-30 2011 Q3 NII=330 NONII=135 GROSS=420 IE=90 AFTER=300 PROV=30
        first 10-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40
        later 10-K 2013-02-22 2010-12-31 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40
        """;

    // Invented, in thousands. The next year's report starts the second quarter on April 2.
    private const string QuarterApart = """
        q1 10-Q 2011-05-05 2011-01-01 2011-03-31 2011 Q1 NII=100 NONII=40 GROSS=130 IE=30 AFTER=90 PROV=10
        q2 10-Q 2011-08-05 2011-04-01 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10
        q3 10-Q 2011-11-04 2011-07-01 2011-09-30 2011 Q3 NII=120 NONII=45 GROSS=150 IE=30 AFTER=110 PROV=10
        q3 10-Q 2011-11-04 2011-01-01 2011-09-30 2011 Q3 NII=330 NONII=135 GROSS=420 IE=90 AFTER=300 PROV=30
        first 10-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40
        again 10-Q 2012-08-03 2011-04-02 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10
        """;

    private const string ExactQuarter =
        "q2 10-Q 2011-08-05 2011-04-01 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10\n";

    // The canonical bank series, from what the loader reads on a day.
    private static List<FinancialFact> Series(
        string rows,
        string day = null,
        Action<List<(string Tag, FinancialFact Fact)>> change = null,
        bool yearsFromReports = false
    )
    {
        var facts = RecordedBankQuarters.Read(rows);
        change?.Invoke(facts);
        if (day != null)
            facts.RemoveAll(f => f.Fact.FiledDate > DateOnly.Parse(day));
        var concepts = facts
            .Select(f => f.Tag)
            .Distinct()
            .ToDictionary(tag => tag, _ => Guid.NewGuid());
        facts.ForEach(f => f.Fact.FinancialConceptId = concepts[f.Tag]);
        List<FinancialFact> Of(string line) =>
            facts.Where(f => f.Tag == RecordedBankQuarters.Tags[line]).Select(f => f.Fact).ToList();

        var bank = new BankTopLineFacts.Components(Of("NII"), Of("NONII"), Of("IE")).With(
            BankSumProof.Of(facts)
        );
        var (sums, priority, withheld) = bank.Read(
            [],
            new Dictionary<Guid, int>(),
            new Dictionary<Guid, FinancialConceptAliases.ConceptRef>(),
            ComparableRevenueTotals.None
        );
        (sums, withheld) = bank.WithoutContradicted(sums, withheld);
        return FlowFactRows.PickWithDerivedQuarters(
            sums,
            priority,
            nonNegative: true,
            ComparableRevenueTotals.None,
            sums,
            [],
            null,
            yearsFromReports: yearsFromReports,
            withheld: withheld,
            bankPeriods: bank.Proof.Periods
        );
    }

    private static FinancialFact Fourth(
        string rows,
        string day = null,
        int year = 2011,
        Action<List<(string Tag, FinancialFact Fact)>> change = null
    ) =>
        Series(rows, day, change)
            .SingleOrDefault(f => f.FiscalYear == year && f.FiscalPeriod == SecFiscalPeriod.Q4);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlignedYear_KeepsTheShownYearItsWitnessAndTheLastDay(bool yearsFromReports)
    {
        var fourth = Series(YearApart, yearsFromReports: yearsFromReports)
            .Single(f => f.FiscalYear == 2011 && f.FiscalPeriod == SecFiscalPeriod.Q4);

        fourth.Value.Should().Be(185_000m);
        (fourth.PeriodStart, fourth.PeriodEnd)
            .Should()
            .Be((new DateOnly(2011, 10, 1), new DateOnly(2011, 12, 31)));
        fourth.FiledDate.Should().Be(new DateOnly(2013, 2, 22));
        fourth
            .WorkedOutFrom.Select(f => f.AccessionNumber)
            .Should()
            .Equal("later", "q1", "q2", "q3");
        fourth.AsFirstFiled.Should().BeFalse();
        fourth.BankPeriods.Kind.Should().Be(BankPeriodMatchKind.AlignedYear);
        fourth.BankPeriods.Selected.Should().BeSameAs(fourth.WorkedOutFrom[0]);
        fourth.BankPeriods.Aligned.AccessionNumber.Should().Be("first");
        fourth.BankPeriods.Aligned.PeriodStart.Should().Be(new DateOnly(2011, 1, 1));
        fourth
            .BankPeriods.Evidence.Select(f => f.AccessionNumber)
            .Distinct()
            .Should()
            .BeEquivalentTo("later", "first", "q1", "q2", "q3");
    }

    // Before the later report the dates leave no day out, and the ordinary quarter needs no such proof.
    [Fact]
    public void AlignedYear_BeforeTheLaterReport_IsTheOrdinaryQuarter()
    {
        var fourth = Fourth(YearApart, "2013-02-21");

        fourth.Value.Should().Be(185_000m);
        fourth.FiledDate.Should().Be(new DateOnly(2012, 2, 24));
        fourth.BankPeriods.Should().BeNull();
    }

    private const string First =
        "first 10-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40";
    private const string Later =
        "later 10-K 2013-02-22 2010-12-31 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40";

    [Theory]
    // No filing states the year on the quarters' first day.
    [InlineData(First, "")]
    // The total is the same and an amount moved between the lines.
    [InlineData(
        First,
        "first 10-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=465 NONII=185 GROSS=585 IE=120 AFTER=425 PROV=40"
    )]
    // One line one unit off.
    [InlineData(
        First,
        "first 10-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=460 NONII=191 GROSS=580 IE=120 AFTER=420 PROV=40"
    )]
    // The newest report on the exact dates replaced the one that matches.
    [InlineData(
        First,
        First
            + "\namended 10-K/A 2012-06-01 2011-01-01 2011-12-31 2011 FY NII=460 NONII=170 GROSS=580 IE=120 AFTER=420 PROV=40"
    )]
    // A report between the two restated the year on the other first day, and the last one took it back.
    [InlineData(
        First,
        First
            + "\nbetween 10-K/A 2012-06-01 2010-12-31 2011-12-31 2011 FY NII=460 NONII=170 GROSS=580 IE=120 AFTER=420 PROV=40"
    )]
    // A report between the two restated one line alone.
    [InlineData(
        First,
        First + "\nbetween 10-K/A 2012-06-01 2011-01-01 2011-12-31 2011 FY NONII=170"
    )]
    // The exact year is stated by a filing that is not a periodic report.
    [InlineData(
        First,
        "first 8-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40"
    )]
    // The exact year states nothing that reconciles its net interest income.
    [InlineData(First, "first 10-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190")]
    // It disagrees with its own interest income and expense.
    [InlineData(
        First,
        "first 10-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190 GROSS=581 IE=120 AFTER=420 PROV=40"
    )]
    // Another year end.
    [InlineData(
        First,
        "first 10-K 2012-02-24 2011-01-01 2011-12-30 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40"
    )]
    // Two days left out.
    [InlineData("later 10-K 2013-02-22 2010-12-31", "later 10-K 2013-02-22 2010-12-30")]
    // The shown year has no reconciliation of its own.
    [InlineData(Later, "later 10-K 2013-02-22 2010-12-31 2011-12-31 2011 FY NII=460 NONII=190")]
    // A second day left out inside the year.
    [InlineData("2011-08-05 2011-04-01", "2011-08-05 2011-04-02")]
    // The nine months on record are one unit from the three quarters in one line.
    [InlineData("NII=330 NONII=135", "NII=330 NONII=136")]
    // And where the lines miss them in opposite directions.
    [InlineData(
        "NII=330 NONII=135 GROSS=420 IE=90 AFTER=300",
        "NII=331 NONII=134 GROSS=421 IE=90 AFTER=301"
    )]
    public void AlignedYear_WithoutTheSameLinesOnExactDates_LeavesTheQuarterEmpty(
        string filed,
        string instead
    )
    {
        YearApart.Should().Contain(filed);
        Fourth(YearApart.Replace(filed, instead)).Should().BeNull();
    }

    // The year is restated on both first days, so its quarters have to be restated too, before or after either report.
    [Theory]
    [InlineData("", null)]
    [InlineData(
        "r1 10-Q/A 2012-06-05 2011-01-01 2011-03-31 2011 Q1 NII=100 NONII=40 GROSS=130 IE=30 AFTER=90 PROV=10",
        null
    )]
    [InlineData(
        """
            r1 10-Q/A 2012-06-05 2011-01-01 2011-03-31 2011 Q1 NII=100 NONII=40 GROSS=130 IE=30 AFTER=90 PROV=10
            r2 10-Q/A 2012-06-05 2011-04-01 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10
            r3 10-Q/A 2012-06-05 2011-07-01 2011-09-30 2011 Q3 NII=120 NONII=45 GROSS=150 IE=30 AFTER=110 PROV=10
            """,
        165
    )]
    public void AlignedYear_ARestatedYear_NeedsItsQuartersFiledAgain(string refiled, int? thousands)
    {
        var rows =
            YearApart
                .Replace("NII=460 NONII=190", "NII=460 NONII=170")
                .Replace("first 10-K 2012-02-24", "second 10-K/A 2012-06-01")
            + "\n"
            + First
            + "\n"
            + refiled;

        (Fourth(rows)?.Value).Should().Be(thousands * 1_000m);
    }

    // A reported fourth quarter is the company's own figure, whatever the dates of the rest.
    [Fact]
    public void AlignedYear_AFourthQuarterIsFiled_KeepsTheFiledOne()
    {
        var fourth = Fourth(
            YearApart
                + "\nlater 10-K 2013-02-22 2011-10-01 2011-12-31 2011 FY NII=131 NONII=55 GROSS=161 IE=30 AFTER=121 PROV=10"
        );

        fourth.Value.Should().Be(186_000m);
        fourth.BankPeriods.Should().BeNull();
        fourth.WorkedOutFrom.Should().BeNull();
    }

    [Fact]
    public void AlignedQuarter_SubtractsTheQuarterOnItsExactDates()
    {
        var fourth = Fourth(QuarterApart);

        fourth.Value.Should().Be(185_000m);
        fourth.FiledDate.Should().Be(new DateOnly(2012, 8, 3));
        fourth
            .WorkedOutFrom.Select(f => f.AccessionNumber)
            .Should()
            .Equal("first", "q1", "q2", "q3");
        fourth.BankPeriods.Kind.Should().Be(BankPeriodMatchKind.AlignedQuarter);
        fourth.BankPeriods.Selected.AccessionNumber.Should().Be("again");
        fourth.BankPeriods.Aligned.PeriodStart.Should().Be(new DateOnly(2011, 4, 1));
    }

    // Without the quarter on its exact dates, nine months that another report states and the three quarters add up to.
    [Fact]
    public void NineMonths_FromAnotherReport_AreTakenFromTheYear()
    {
        var fourth = Fourth(QuarterApart.Replace(ExactQuarter, ""));

        fourth.Value.Should().Be(185_000m);
        fourth.WorkedOutFrom.Select(f => f.AccessionNumber).Should().Equal("first", "q3");
        fourth.WorkedOutFrom[1].PeriodStart.Should().Be(new DateOnly(2011, 1, 1));
        fourth.BankPeriods.Kind.Should().Be(BankPeriodMatchKind.NineMonths);
    }

    private const string NineMonthsOfQ3 =
        "q3 10-Q 2011-11-04 2011-01-01 2011-09-30 2011 Q3 NII=330 NONII=135 GROSS=420 IE=90 AFTER=300 PROV=30";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void NineMonths_OnlyTheSubtractedSourceNeedsTheYearsLabel(
        bool yearsFromReports,
        bool sourceHasOwnLabel
    )
    {
        var rows = QuarterApart
            .Replace(ExactQuarter, "")
            .Replace("first 10-K 2012-02-24", "first 10-K 2013-02-22");
        rows =
            (
                sourceHasOwnLabel
                    ? rows.Replace("2011-04-02 2011-06-30 2011 Q2", "2011-04-02 2011-06-30 2012 Q2")
                    : rows.Replace(
                        NineMonthsOfQ3,
                        NineMonthsOfQ3
                            .Replace("q3 10-Q 2011-11-04", "months 10-Q 2012-11-04")
                            .Replace("2011 Q3", "2012 Q3")
                    )
            )
            + "\nfirst 10-K 2013-02-22 2012-01-01 2012-12-31 2012 FY NII=600 NONII=200 GROSS=720 IE=120";

        var fourth = Series(rows, yearsFromReports: yearsFromReports)
            .SingleOrDefault(f => f.FiscalYear == 2011 && f.FiscalPeriod == SecFiscalPeriod.Q4);

        if (yearsFromReports && !sourceHasOwnLabel)
        {
            fourth.Should().BeNull();
            return;
        }
        fourth.Should().NotBeNull();
        fourth.Value.Should().Be(185_000m);
        fourth.FiledDate.Should().Be(new DateOnly(2013, 2, 22));
        fourth.BankPeriods.Kind.Should().Be(BankPeriodMatchKind.NineMonths);
        fourth.WorkedOutFrom[1].FiscalYear.Should().Be(sourceHasOwnLabel ? 2011 : 2012);
    }

    [Theory]
    // Neither the exact quarter nor the nine months are on record.
    [InlineData(NineMonthsOfQ3, "")]
    // The nine months start a day late too.
    [InlineData("2011-11-04 2011-01-01 2011-09-30", "2011-11-04 2011-01-02 2011-09-30")]
    // They end before the third quarter does.
    [InlineData("2011-01-01 2011-09-30", "2011-01-01 2011-09-29")]
    // Only the report that misdates the quarter states them.
    [InlineData(
        "q3 10-Q 2011-11-04 2011-01-01 2011-09-30",
        "again 10-Q 2012-08-03 2011-01-01 2011-09-30"
    )]
    // Their total agrees and their lines do not.
    [InlineData(
        "NII=330 NONII=135 GROSS=420 IE=90 AFTER=300",
        "NII=335 NONII=130 GROSS=425 IE=90 AFTER=305"
    )]
    // One unit from the quarters.
    [InlineData("NII=330 NONII=135", "NII=330 NONII=134")]
    // A later report restates them.
    [InlineData(
        NineMonthsOfQ3,
        NineMonthsOfQ3
            + "\nagain3 10-Q 2012-11-02 2011-01-01 2011-09-30 2011 Q3 NII=330 NONII=125 GROSS=420 IE=90 AFTER=300 PROV=30"
    )]
    // Two days left out.
    [InlineData("2012-08-03 2011-04-02", "2012-08-03 2011-04-03")]
    public void NineMonths_WithoutAFilingThatHoldsTheDay_LeaveTheQuarterEmpty(
        string filed,
        string instead
    )
    {
        var rows = QuarterApart.Replace(ExactQuarter, "");
        rows.Should().Contain(filed);
        Fourth(rows.Replace(filed, instead)).Should().BeNull();
    }

    // The comparative restates the quarter, so the year as filed and the quarter as first filed are of another basis.
    [Theory]
    [InlineData(
        "NII=110 NONII=50 GROSS=140 IE=30 AFTER=100",
        "NII=112 NONII=48 GROSS=142 IE=30 AFTER=102"
    )]
    [InlineData(
        "NII=110 NONII=50 GROSS=140 IE=30 AFTER=100",
        "NII=110 NONII=60 GROSS=140 IE=30 AFTER=100"
    )]
    public void AlignedQuarter_TheShownOneStatesOtherLines_LeavesTheQuarterEmpty(
        string lines,
        string restated
    )
    {
        const string again = "again 10-Q 2012-08-03 2011-04-02 2011-06-30 2011 Q2 ";
        Fourth(QuarterApart.Replace(again + lines, again + restated)).Should().BeNull();
    }

    // The next year's report starts the second or the third quarter on the day the one before it ends.
    private static string EarlyQuarter(int quarter) =>
        quarter == 2
            ? QuarterApart.Replace("2012-08-03 2011-04-02", "2012-08-03 2011-03-31")
            : QuarterApart[..QuarterApart.IndexOf("again")]
                + "again 10-Q 2012-11-02 2011-06-30 2011-09-30 2011 Q3 NII=120 NONII=45 GROSS=150 IE=30 AFTER=110 PROV=10";

    [Theory]
    [InlineData(2, "2012-08-03", "2011-03-31")]
    [InlineData(3, "2012-11-02", "2011-06-30")]
    public void EarlyQuarter_SubtractsTheQuarterOnItsExactDates(
        int quarter,
        string filed,
        string early
    )
    {
        var fourth = Fourth(EarlyQuarter(quarter));

        fourth.Value.Should().Be(185_000m);
        fourth.FiledDate.Should().Be(DateOnly.Parse(filed));
        fourth
            .WorkedOutFrom.Select(f => f.AccessionNumber)
            .Should()
            .Equal("first", "q1", "q2", "q3");
        fourth.WorkedOutFrom[quarter].PeriodStart.Should().Be(DateOnly.Parse(early).AddDays(1));
        fourth.BankPeriods.Kind.Should().Be(BankPeriodMatchKind.AlignedQuarter);
        fourth.BankPeriods.Selected.AccessionNumber.Should().Be("again");
        fourth.BankPeriods.Selected.PeriodStart.Should().Be(DateOnly.Parse(early));
        fourth.BankPeriods.Aligned.AccessionNumber.Should().Be($"q{quarter}");
        fourth
            .BankPeriods.Evidence.Select(f => f.AccessionNumber)
            .Distinct()
            .Should()
            .BeEquivalentTo("first", "q1", "q2", "q3", "again");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void EarlyQuarter_BeforeTheLaterReport_IsTheOrdinaryQuarter(int quarter)
    {
        var fourth = Fourth(EarlyQuarter(quarter), "2012-08-02");

        fourth.Value.Should().Be(185_000m);
        fourth.BankPeriods.Should().BeNull();
    }

    // The same lines stated on the exact dates are the whole proof, for either quarter.
    [Theory]
    // No report states the quarter on its exact dates, though the nine months still add up.
    [InlineData("exact 8-K", "missing")]
    // An amount moved between the lines, so only the totals agree.
    [InlineData("exact 10-Q", "moved")]
    // One line is one unit off.
    [InlineData("exact 10-Q", "one unit")]
    // Nothing reconciles its net interest income.
    [InlineData("exact 10-Q", "bare")]
    // The report that misdates the quarter is the one that states it exactly too.
    [InlineData("again 10-Q", "same report")]
    // It ends a day earlier.
    [InlineData("exact 10-Q", "other end")]
    // A newer report on the exact dates replaced it.
    [InlineData("exact 10-Q", "amended")]
    // A newer report states one line otherwise, on the exact dates or on the early ones.
    [InlineData("exact 10-Q", "one line, exact dates")]
    [InlineData("exact 10-Q", "one line, early dates")]
    // It is stated in another currency or for a part of the company.
    [InlineData("exact 10-Q", "other unit")]
    [InlineData("exact 10-Q", "segment")]
    public void EarlyQuarter_WithoutTheSameLinesFromAnotherReport_LeavesTheQuarterEmpty(
        string filing,
        string change
    )
    {
        foreach (var quarter in new[] { 2, 3 })
        {
            var (start, end, form) =
                quarter == 2
                    ? ("2011-04-01", "2011-06-30", "q2 10-Q 2011-08-05")
                    : ("2011-07-01", "2011-09-30", "q3 10-Q 2011-11-04");
            var lines =
                quarter == 2
                    ? (Interest: 110, Other: 50, Gross: 140, After: 100)
                    : (Interest: 120, Other: 45, Gross: 150, After: 110);
            var stated = $"{form} {start} {end} 2011 Q{quarter} {Lines(0, 0)}";
            var rows = EarlyQuarter(quarter);
            rows.Should().Contain(stated);

            // The exact quarter by itself, so that the rest of its report stays.
            var span = $"2011-11-20 {start} {end} 2011 Q{quarter}";
            string Later(string first) => $"\nnew 10-Q 2012-06-01 {first} {end} 2011 Q{quarter} ";
            var early = DateOnly.Parse(start).AddDays(-1).ToString("yyyy-MM-dd");
            var instead = change switch
            {
                "missing" => $"{filing} {span} {Lines(0, 0)}",
                "moved" => $"{filing} {span} {Lines(5, -5)}",
                "one unit" => $"{filing} {span} {Lines(0, 1)}",
                "bare" => $"{filing} {span} NII={lines.Interest} NONII={lines.Other}",
                "same report" => $"{filing} {span} {Lines(0, 0)}",
                "other end" => $"{filing} {span} {Lines(0, 0)}".Replace(
                    end,
                    end.Replace("30", "29")
                ),
                "amended" => $"{filing} {span} {Lines(0, 0)}{Later(start)}{Lines(0, -5)}",
                "one line, exact dates" =>
                    $"{filing} {span} {Lines(0, 0)}{Later(start)}NONII={lines.Other - 5}",
                "one line, early dates" =>
                    $"{filing} {span} {Lines(0, 0)}{Later(early)}NII={lines.Interest - 5}",
                _ => $"{filing} {span} {Lines(0, 0)}",
            };

            Fourth(rows.Replace(stated, instead), change: Restate)
                .Should()
                .BeNull($"quarter {quarter} with {change}");

            // The unchanged quarter from that same added report is accepted, so the change alone refuses it.
            Fourth(rows.Replace(stated, $"exact 10-Q {span} {Lines(0, 0)}"))
                .Value.Should()
                .Be(185_000m);

            string Lines(int interest, int other) =>
                $"NII={lines.Interest + interest} NONII={lines.Other + other}"
                + $" GROSS={lines.Gross + interest} IE=30 AFTER={lines.After + interest} PROV=10";

            void Restate(List<(string Tag, FinancialFact Fact)> facts)
            {
                foreach (var (_, fact) in facts.Where(f => f.Fact.AccessionNumber == "exact"))
                {
                    if (change == "other unit")
                        fact.Unit = "EUR";
                    if (change == "segment")
                        fact.DimensionsKey = "segment";
                }
            }
        }
    }

    [Theory]
    // The first quarter starts on the day before the year.
    [InlineData("q1 10-Q 2011-05-05 2011-01-01", "q1 10-Q 2011-05-05 2010-12-31")]
    // Two days early.
    [InlineData("2012-08-03 2011-03-31", "2012-08-03 2011-03-30")]
    // The third quarter is early too.
    [InlineData("q3 10-Q 2011-11-04 2011-07-01", "q3 10-Q 2011-11-04 2011-06-30")]
    // The third quarter leaves a day out.
    [InlineData("q3 10-Q 2011-11-04 2011-07-01", "q3 10-Q 2011-11-04 2011-07-02")]
    // The year starts a day before the first quarter.
    [InlineData("first 10-K 2012-02-24 2011-01-01", "first 10-K 2012-02-24 2010-12-31")]
    // The nine months are one unit from the quarters in one line.
    [InlineData("NII=330 NONII=135", "NII=330 NONII=136")]
    // Also where they carry an early first day themselves.
    [InlineData(
        "2011-01-01 2011-09-30 2011 Q3 NII=330 NONII=135",
        "2010-12-30 2011-09-30 2011 Q3 NII=330 NONII=136"
    )]
    // Their total agrees and their lines do not.
    [InlineData(
        "NII=330 NONII=135 GROSS=420 IE=90 AFTER=300",
        "NII=331 NONII=134 GROSS=421 IE=90 AFTER=301"
    )]
    public void EarlyQuarter_AnotherSlipOrOtherNineMonths_LeavesTheQuarterEmpty(
        string filed,
        string instead
    )
    {
        var rows = EarlyQuarter(2);
        rows.Should().Contain(filed);
        Fourth(rows.Replace(filed, instead)).Should().BeNull();
    }

    // A later report restates the year, in total or between its lines, and none restates the quarters.
    [Theory]
    [InlineData("NII=460 NONII=170 GROSS=580 IE=120 AFTER=420 PROV=40")]
    [InlineData("NII=470 NONII=180 GROSS=590 IE=120 AFTER=430 PROV=40")]
    public void EarlyQuarter_OnlyTheYearIsRestated_LeavesTheQuarterEmpty(string restated)
    {
        var rows =
            EarlyQuarter(2) + $"\nlater 10-K 2013-02-22 2011-01-01 2011-12-31 2011 FY {restated}";

        Fourth(rows, "2013-02-21").Value.Should().Be(185_000m);
        Fourth(rows).Should().BeNull();
    }

    [Theory]
    [InlineData("2011-02-28", "2011-02-28", null)]
    [InlineData("2011-08-07", "2011-05-06", null)]
    [InlineData("2011-08-08", "2011-08-08", "0000950123-10-074384")]
    [InlineData(null, "2013-02-22", "0000950123-10-074384")]
    public void UsBancorp_TheQuarterFirstFiledProvesTheEarlyOne(
        string day,
        string filed,
        string exact
    )
    {
        var fourth = Fourth(RecordedBankQuarters.UsBancorp2010, day, 2010);

        fourth.Value.Should().Be(4_668_000_000m);
        fourth.FiledDate.Should().Be(DateOnly.Parse(filed));
        (fourth.BankPeriods?.Aligned.AccessionNumber).Should().Be(exact);
    }

    // The quarters miss the nine months by one million, which only a stated precision could explain.
    [Theory]
    [InlineData(null, false)]
    [InlineData(-6, true)]
    public void FifthThird_OneMillionFromTheNineMonths_NeedsTheFilingsOwnPrecision(
        int? decimals,
        bool shown
    )
    {
        var fourth = Fourth(
            RecordedBankQuarters.FifthThird2010,
            year: 2010,
            change: facts => facts.ForEach(f => f.Fact.Decimals = decimals)
        );

        (fourth?.Value).Should().Be(shown ? 1_568_000_000m : null);
    }

    [Theory]
    [InlineData("2011-08-08", 520_107_000, false)]
    [InlineData("2013-02-27", 520_107_000, true)]
    [InlineData("2013-02-28", null, false)]
    public void Zions_TheYearMovesIncomeBetweenItsLines_LeavesTheQuarterEmpty(
        string day,
        int? value,
        bool aligned
    )
    {
        var fourth = Fourth(RecordedBankQuarters.Zions2010, day, 2010);

        (fourth?.Value).Should().Be(value);
        (fourth?.BankPeriods != null).Should().Be(aligned);
    }

    // The year and the second quarter are both a day off until the 10-K for 2013. Its quarters are the revised ones, as
    // the newest nine months have them.
    [Theory]
    [InlineData("2014-02-25", null)]
    [InlineData("2014-02-26", 347_656_000)]
    public void FirstCitizens_TwoSlips_WaitForTheYearOnItsExactDates(string day, int? value)
    {
        var fourth = Fourth(RecordedBankQuarters.FirstCitizens2011, day);

        (fourth?.Value).Should().Be(value);
        (fourth?.FiledDate).Should().Be(value == null ? null : DateOnly.Parse(day));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-3, true)]
    [InlineData(int.MaxValue, false)]
    public void Synovus_OneThousandFromTheNineMonths_NeedsTheFilingsOwnPrecision(
        int? decimals,
        bool shown
    )
    {
        var fourth = Fourth(
            RecordedBankQuarters.Synovus2010,
            year: 2010,
            change: facts => facts.ForEach(f => f.Fact.Decimals = decimals)
        );

        (fourth?.Value).Should().Be(shown ? 321_857_000m : null);
    }

    // The precision of one line says nothing of the other three figures.
    [Fact]
    public void Synovus_OneFigureWithoutPrecision_LeavesTheQuarterEmpty()
    {
        Fourth(
                RecordedBankQuarters.Synovus2010,
                year: 2010,
                change: facts =>
                {
                    foreach (var (tag, fact) in facts)
                        fact.Decimals =
                            tag == "NoninterestIncome" && fact.FiscalPeriod == SecFiscalPeriod.Q1
                                ? null
                                : -3;
                }
            )
            .Should()
            .BeNull();
    }

    [Theory]
    [InlineData("2011-11-18", 109_237_000, "2011-11-18", false)]
    [InlineData("2012-11-20", 109_237_000, "2012-08-07", false)]
    [InlineData("2012-11-21", null, null, false)]
    [InlineData("2013-11-25", null, null, false)]
    [InlineData("2013-11-26", 109_237_000, "2013-11-26", true)]
    public void WashingtonFederal_InterestIncomeTaggedAsNet_FollowsWhatEachDayProves(
        string day,
        int? value,
        string filed,
        bool aligned
    )
    {
        var fourth = Fourth(
            RecordedBankQuarters.WashingtonFederal
                + "\n"
                + RecordedBankQuarters.WashingtonFederalInterims2011,
            day
        );

        (fourth?.Value).Should().Be(value);
        (fourth?.FiledDate).Should().Be(filed == null ? null : DateOnly.Parse(filed));
        (fourth?.BankPeriods != null).Should().Be(aligned);
        if (!aligned)
            return;
        fourth.BankPeriods.Aligned.AccessionNumber.Should().Be("0001200836-11-000020");
        fourth.BankPeriods.Aligned.Value.Should().Be(442_872_000m);
        fourth
            .BankPeriods.Evidence.Where(f => f.AccessionNumber == "0001200836-11-000020")
            .Select(f => f.Value)
            .Should()
            .BeEquivalentTo([644_635_000m, 227_696_000m, 323_835_000m, 93_104_000m, 25_933_000m]);
    }

    // The restated year goes with the quarters filed again beside it. The year as first filed keeps its own quarter.
    [Theory]
    [InlineData("2011-11-09", 95_107_000, false)]
    [InlineData("2012-02-28", null, false)]
    [InlineData("2012-02-29", 92_491_000, false)]
    [InlineData("2013-02-26", 92_491_000, true)]
    public void ParkNational_RestatedYear_NeverMixesWithTheYearFirstFiled(
        string day,
        int? value,
        bool aligned
    )
    {
        var fourth = Fourth(RecordedBankQuarters.ParkNational, day, 2010);

        (fourth?.Value).Should().Be(value);
        (fourth?.BankPeriods != null).Should().Be(aligned);
    }

    [Fact]
    public void ParkNational_QuartersNotFiledAgain_LeavesTheRestatedYearsQuarterEmpty()
    {
        var rows = string.Join(
            '\n',
            RecordedBankQuarters.ParkNational.Split('\n').Where(row => !row.Contains("10-Q/A 2012"))
        );

        Fourth(rows, "2011-11-09", 2010).Value.Should().Be(95_107_000m);
        Fourth(rows, year: 2010).Should().BeNull();
    }

    [Theory]
    [InlineData("2012-02-23", 2_090_000_000L)]
    [InlineData("2012-02-24", null)]
    [InlineData(null, null)]
    public void Regions_OnlyTheYearIsRestated_LeavesTheQuarterEmpty(string day, long? value)
    {
        (Fourth(RecordedBankQuarters.Regions2010, day, 2010)?.Value).Should().Be(value);
    }

    [Theory]
    [InlineData("2016-02-26", "2016-02-26", false)]
    [InlineData("2016-08-05", "2016-08-05", true)]
    [InlineData(null, "2018-02-27", true)]
    public void HomeBancShares_TheQuarterFirstFiledProvesItsDates(
        string day,
        string filed,
        bool aligned
    )
    {
        var fourth = Fourth(RecordedBankQuarters.HomeBancShares, day, 2015);

        fourth.Value.Should().Be(117_357_000m);
        fourth.FiledDate.Should().Be(DateOnly.Parse(filed));
        (fourth.BankPeriods != null).Should().Be(aligned);
    }

    // A bank whose dates leave no day out keeps no evidence, and its quarter is worked out as before.
    [Fact]
    public void Of_DatesLeaveNoDayOut_HoldsNoEvidence()
    {
        var facts = RecordedBankQuarters.Read(
            YearApart.Replace("2010-12-31 2011-12-31", "2011-01-01 2011-12-31")
        );

        BankSumProof.Of(facts).Should().BeSameAs(BankSumProof.None);
        BankSumProof.Of(RecordedBankQuarters.Read(YearApart)).Periods.Should().NotBeNull();
    }

    // Evidence read later than the rows says nothing of the day the rows were read.
    [Theory]
    [InlineData("2013-02-22", true)]
    [InlineData("2013-02-21", false)]
    public void KnownOn_TheShownYearIsFiledLater_ProvesNothing(string day, bool proves)
    {
        var rows = Series(YearApart);
        var year = rows.Single(f => f.FiscalPeriod == SecFiscalPeriod.FullYear);
        var quarters = rows.Where(f =>
                f.FiscalPeriod is SecFiscalPeriod.Q1 or SecFiscalPeriod.Q2 or SecFiscalPeriod.Q3
            )
            .OrderBy(f => f.PeriodStart)
            .ToList();
        var evidence = BankSumProof.Of(RecordedBankQuarters.Read(YearApart)).Periods;

        var reading = FourthQuarterProof.ReadBankPeriods(
            year,
            quarters,
            [year, .. quarters],
            evidence.KnownOn(DateOnly.Parse(day))
        );

        (reading != null).Should().Be(proves);
        if (proves)
            reading.Sources.Should().Equal([year, .. quarters]);
    }

    // The proof is of the shown figure: another figure for the year takes the quarter with it.
    [Theory]
    [InlineData(650_000, true)]
    [InlineData(640_000, false)]
    public void WithoutReplacedYears_TheYearShowsAnotherFigure_DropsTheQuarter(
        int shown,
        bool stays
    )
    {
        var rows = Series(YearApart);
        var fourth = rows.Single(f => f.FiscalPeriod == SecFiscalPeriod.Q4);
        var history = rows.ConvertAll(f =>
        {
            if (f.FiscalPeriod != SecFiscalPeriod.FullYear)
                return f;
            var year = f.Restamped(f.FiscalYear, f.FiscalPeriod);
            year.Value = shown;
            return year;
        });

        DerivedFourthQuarter.WithoutReplacedYears(history).Contains(fourth).Should().Be(stays);
    }

    // A quarter as first filed at the same figure may not take its place: it has other sources and another day.
    [Fact]
    public void FirstFiled_TheSameFigure_KeepsTheQuarterOfTheShownYear()
    {
        var fourth = Fourth(YearApart);

        FirstFiledReleaseChecks
            .NoStore.TakesOver(fourth.MarkedAsFirstFiled(), fourth)
            .Should()
            .BeFalse();
        FourthQuarterProof.AsFirstFiled(fourth, Series(YearApart)).Should().BeNull();
    }
}
