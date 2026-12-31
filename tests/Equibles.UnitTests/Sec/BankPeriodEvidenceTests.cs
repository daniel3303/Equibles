using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// What may not prove a bank's fourth quarter across dates a day apart, asked of
/// <see cref="FourthQuarterProof.ReadBankPeriods"/> itself, whose caller can hold more than one day's filings.
/// </summary>
public class BankPeriodEvidenceTests
{
    // Invented, in thousands. The fourth quarter is 185.
    private const string Quarters = """
        q1 10-Q 2011-05-05 2011-01-01 2011-03-31 2011 Q1 NII=100 NONII=40 GROSS=130 IE=30 AFTER=90 PROV=10
        q2 10-Q 2011-08-05 2011-04-01 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10
        q3 10-Q 2011-11-04 2011-07-01 2011-09-30 2011 Q3 NII=120 NONII=45 GROSS=150 IE=30 AFTER=110 PROV=10
        q3 10-Q 2011-11-04 2011-01-01 2011-09-30 2011 Q3 NII=330 NONII=135 GROSS=420 IE=90 AFTER=300 PROV=30
        first 10-K 2012-02-24 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40

        """;

    private const string YearApart =
        Quarters
        + "later 10-K 2013-02-22 2010-12-31 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40\n";

    private const string QuarterApart =
        Quarters
        + "again 10-Q 2012-08-03 2011-04-02 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10\n";

    private const string EarlyQuarter =
        Quarters
        + "again 10-Q 2012-08-03 2011-03-31 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10\n";

    private const string ExactQuarter =
        "q2 10-Q 2011-08-05 2011-04-01 2011-06-30 2011 Q2 NII=110 NONII=50 GROSS=140 IE=30 AFTER=100 PROV=10\n";

    private const string NineMonths =
        "q3 10-Q 2011-11-04 2011-01-01 2011-09-30 2011 Q3 NII=330 NONII=135 GROSS=420 IE=90 AFTER=300 PROV=30\n";

    // The newest sum of each period by the day the rows are read, with evidence that can hold later filings.
    private static FourthQuarterReading Read(
        string rows,
        Action<List<(string Tag, FinancialFact Fact)>> change = null,
        string day = null,
        Func<BankPeriodEvidence, BankPeriodEvidence> scope = null,
        Func<
            List<(string Tag, FinancialFact Fact)>,
            IReadOnlyCollection<PublishedIncomeStatement.SourceFiling>
        > holds = null
    )
    {
        var facts = RecordedBankQuarters.Read(rows);
        change?.Invoke(facts);
        var heldFilings = holds?.Invoke(facts);
        var known = day == null ? DateOnly.MaxValue : DateOnly.Parse(day);
        List<FinancialFact> Of(string line) =>
            facts
                .Where(f => f.Tag == RecordedBankQuarters.Tags[line] && f.Fact.FiledDate <= known)
                .Select(f => f.Fact)
                .ToList();
        var (sums, _) = BankTopLine.Fold([], Of("NII"), Of("NONII"), new Dictionary<Guid, int>());
        FinancialFact Newest(DateOnly end, int shortest, int longest) =>
            sums.Where(f =>
                    f.PeriodEnd == end
                    && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber is var days
                    && days >= shortest
                    && days <= longest
                )
                .OrderBy(f => f.FiledDate)
                .ThenByDescending(f => f.PeriodStart)
                .Last();

        var evidence =
            heldFilings == null
                ? BankSumProof.Of(facts).Periods
                : BankSumProof.OfWithOwnership(
                    facts,
                    [],
                    signedFilings: [],
                    heldFilings: heldFilings
                ).Periods;
        return FourthQuarterProof.ReadBankPeriods(
            Newest(new(2011, 12, 31), 350, 380),
            [
                Newest(new(2011, 3, 31), 80, 119),
                Newest(new(2011, 6, 30), 80, 119),
                Newest(new(2011, 9, 30), 80, 119),
            ],
            sums,
            scope == null ? evidence : scope(evidence)
        );
    }

    private static decimal? Amount(FourthQuarterReading reading) =>
        reading == null
            ? null
            : reading.Sources[0].Value - reading.Sources.Skip(1).Sum(f => f.Value);

    [Theory]
    [InlineData(YearApart, BankPeriodMatchKind.AlignedYear)]
    [InlineData(QuarterApart, BankPeriodMatchKind.AlignedQuarter)]
    [InlineData(EarlyQuarter, BankPeriodMatchKind.AlignedQuarter)]
    public void Read_UnchangedFilings_ProveTheQuarter(string rows, BankPeriodMatchKind kind)
    {
        var reading = Read(rows);

        Amount(reading).Should().Be(185_000m);
        reading.BankPeriods.Kind.Should().Be(kind);
    }

    // One report's two contexts are one statement, however it dates them.
    [Theory]
    [InlineData(YearApart, "first 10-K 2012-02-24 2011-01-01", "later 10-K 2013-02-22 2011-01-01")]
    [InlineData(QuarterApart, "q2 10-Q 2011-08-05 2011-04-01", "again 10-Q 2012-08-03 2011-04-01")]
    [InlineData(EarlyQuarter, "q2 10-Q 2011-08-05 2011-04-01", "again 10-Q 2012-08-03 2011-04-01")]
    public void Read_OnlyTheShownReportHasTheExactDates_ProvesNothing(
        string rows,
        string filed,
        string instead
    )
    {
        rows.Should().Contain(filed).And.Contain(NineMonths);

        Read(rows.Replace(NineMonths, "").Replace(filed, instead)).Should().BeNull();
    }

    // The shown report repeats the exact dates beside an independent one, which still proves them.
    [Fact]
    public void Read_TheShownReportStatesTheExactDatesToo_IsProvenByTheOther()
    {
        var reading = Read(
            YearApart
                + "later 10-K 2013-02-22 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40"
        );

        Amount(reading).Should().Be(185_000m);
        reading.BankPeriods.Aligned.AccessionNumber.Should().Be("first");
    }

    // The nine months add up either way. They cannot settle what another report leaves open about the quarter.
    [Theory]
    [InlineData("NII=115 NONII=45 GROSS=145 IE=30 AFTER=105 PROV=10")]
    [InlineData("NONII=45")]
    [InlineData("NII=115")]
    // The same lines, without what reconciles them.
    [InlineData("NII=110 NONII=50")]
    public void Read_TheExactQuarterProvesNothing_NineMonthsDoNotReplaceIt(string lines)
    {
        var rows = QuarterApart.Replace(
            ExactQuarter,
            $"q2 10-Q 2011-08-05 2011-04-01 2011-06-30 2011 Q2 {lines}\n"
        );

        Read(rows).Should().BeNull();
    }

    // Nine months contradict the quarters whatever first day they carry, and by one line alone.
    [Theory]
    [InlineData("2010-12-31", "NII=330 NONII=136 GROSS=420 IE=90 AFTER=300 PROV=30")]
    [InlineData("2010-12-30", "NII=330 NONII=136 GROSS=420 IE=90 AFTER=300 PROV=30")]
    [InlineData("2011-01-01", "NONII=136")]
    [InlineData("2010-12-31", "NONII=136")]
    public void Read_NineMonthsOnAnyFirstDayDisagree_ProvesNothing(string start, string lines)
    {
        foreach (var rows in new[] { YearApart, QuarterApart, EarlyQuarter })
        {
            var moved = $"q3 10-Q 2011-11-04 {start} 2011-09-30 2011 Q3 {lines}\n";
            Read(rows.Replace(NineMonths, moved)).Should().BeNull();
            // Beside the agreeing nine months too, when it is as new.
            Read(rows + moved.Replace("q3 10-Q", "other 10-Q")).Should().BeNull();
        }
    }

    // The annual report stands on the quarter's lines as they were then. Only the total outlived the revision.
    [Theory]
    [InlineData(QuarterApart)]
    [InlineData(EarlyQuarter)]
    public void Read_AQuartersLinesAreRevisedAfterTheYear_ProvesNothing(string rows)
    {
        rows = rows.Replace(NineMonths, "")
            .Replace(
                ExactQuarter,
                "q2 10-Q 2011-08-05 2011-04-01 2011-06-30 2011 Q2 NII=115 NONII=45 GROSS=145 IE=30 AFTER=105 PROV=10\n"
                    + ExactQuarter.Replace("q2 10-Q 2011-08-05", "revised 10-Q/A 2012-06-01")
            );

        Read(rows).Should().BeNull();
        // The next annual report repeats the year after the revision, so the revised lines are its own.
        Amount(
                Read(
                    rows
                        + "next 10-K 2013-02-22 2011-01-01 2011-12-31 2011 FY NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40"
                )
            )
            .Should()
            .Be(185_000m);
    }

    // A report of 2014 shows the first quarter's figure to be interest before expense. Nobody knew that in 2013.
    private const string LaterProof =
        "future 10-Q 2014-05-05 2011-01-01 2011-03-31 2011 Q1 NII=100 IE=30 AFTER=60 PROV=10\n";

    [Fact]
    public void KnownOn_ALaterReportDisprovesALine_ReadsItAsOfTheDay()
    {
        const string day = "2013-02-22";
        BankPeriodEvidence On(BankPeriodEvidence evidence) => evidence.KnownOn(DateOnly.Parse(day));

        Amount(Read(YearApart + LaterProof, day: day, scope: On)).Should().Be(185_000m);
        Read(YearApart + LaterProof).Should().BeNull();
    }

    [Theory]
    [InlineData("2013-02-22", "2014-12-31", true)]
    [InlineData("2013-02-21", "2014-12-31", false)]
    [InlineData("2014-12-31", "2013-02-21", false)]
    public void KnownOn_ASecondDay_NeverWidensTheFirst(string first, string second, bool proves)
    {
        var reading = Read(
            YearApart,
            scope: evidence =>
                evidence.KnownOn(DateOnly.Parse(first)).KnownOn(DateOnly.Parse(second))
        );

        (reading != null).Should().Be(proves);
    }

    [Fact]
    public void KnownOn_AHeldYearCannotBecomeAnIndependentWitness()
    {
        const string day = "2013-02-22";
        var rows = YearApart.Replace(
            "AFTER=420 PROV=40\nlater",
            "AFTER=420 PROV=40 COST=400 PRETAX=270\nlater",
            StringComparison.Ordinal
        );
        rows.Should().NotBe(YearApart);
        BankPeriodEvidence On(BankPeriodEvidence evidence) => evidence.KnownOn(DateOnly.Parse(day));

        Read(rows, holds: facts => Hold(facts, "first")).Should().BeNull();
        Amount(Read(rows, holds: _ => [])).Should().Be(185_000m);
        Amount(Read(rows, day: day, scope: On, holds: _ => [])).Should().Be(185_000m);
        Amount(Read(rows, day: day, scope: On)).Should().Be(185_000m);
        Read(rows, day: day, scope: On, holds: facts => Hold(facts, "first")).Should().BeNull();
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, 185_000)]
    public void KnownOn_AnEarlierRepeatNeedsItsOwnClosingArithmetic(bool closed, int? amount)
    {
        const string amendments =
            "amended 10-K/A 2012-06-01 2011-01-01 2011-12-31 2011 FY "
            + "NII=460 NONII=190 GROSS=580 IE=120 AFTER=420 PROV=40 COST=400 PRETAX=270\n";
        const string day = "2013-02-22";
        var rows =
            (
                closed
                    ? YearApart.Replace(
                        "AFTER=420 PROV=40\nlater",
                        "AFTER=420 PROV=40 COST=400 PRETAX=210\nlater",
                        StringComparison.Ordinal
                    )
                    : YearApart
            ) + amendments;
        BankPeriodEvidence On(BankPeriodEvidence evidence) => evidence.KnownOn(DateOnly.Parse(day));

        var full = Read(rows, holds: facts => Hold(facts, "amended"));
        var scoped = Read(rows, day: day, scope: On, holds: facts => Hold(facts, "amended"));

        Amount(full).Should().Be(amount);
        Amount(scoped).Should().Be(amount);
        if (closed)
        {
            full.BankPeriods.Aligned.AccessionNumber.Should().Be("first");
            scoped.BankPeriods.Aligned.AccessionNumber.Should().Be("first");
        }
    }

    private static PublishedIncomeStatement.SourceFiling[] Hold(
        List<(string Tag, FinancialFact Fact)> facts,
        string accession
    )
    {
        var documentId = Guid.NewGuid();
        var column = facts.Where(line => line.Fact.AccessionNumber == accession).ToList();
        column.ForEach(line => line.Fact.DocumentId = documentId);
        var fact = column[0].Fact;
        return
        [
            new(
                documentId,
                fact.EquityIssuerId,
                accession,
                fact.Form,
                fact.FiledDate,
                fact.PeriodEnd
            ),
        ];
    }

    // The provision route closes, but the report states the interest income of that very column twice.
    [Theory]
    [InlineData("GROSS=140", "GROSS=140 GROSS=141")]
    [InlineData("IE=30 AFTER=100", "IE=30 IE=31 AFTER=100")]
    [InlineData("AFTER=100", "AFTER=100 AFTER=101")]
    [InlineData("AFTER=100 PROV=10", "AFTER=100 PROV=10 PROV=11")]
    [InlineData("NONII=50", "NONII=50 NONII=51")]
    public void Read_TheExactQuarterStatesALineTwice_ProvesNothing(string line, string twice)
    {
        foreach (var rows in new[] { QuarterApart, EarlyQuarter })
        {
            var exact = ExactQuarter.Replace(line, twice);
            exact.Should().NotBe(ExactQuarter);
            Read(rows.Replace(ExactQuarter, exact)).Should().BeNull();
        }
    }

    [Theory]
    [InlineData("one line of another quarter")]
    [InlineData("every line of another quarter")]
    [InlineData("one line of another year")]
    [InlineData("every line of an earlier year")]
    [InlineData("one line from another document")]
    [InlineData("one line read off a statement table")]
    [InlineData("every line read off a statement table")]
    public void Read_TheExactQuartersFactsDoNotBelongTogether_ProvesNothing(string change)
    {
        void Change(List<(string Tag, FinancialFact Fact)> facts)
        {
            var documents = facts
                .Select(f => f.Fact.AccessionNumber)
                .Distinct()
                .ToDictionary(accession => accession, _ => Guid.NewGuid());
            facts.ForEach(f => f.Fact.DocumentId = documents[f.Fact.AccessionNumber]);
            foreach (
                var (tag, fact) in facts.Where(f =>
                    f.Fact.AccessionNumber == "q2"
                    && (change.StartsWith("every") || f.Tag == "NoninterestIncome")
                )
            )
                switch (change[(change.IndexOf("line ") + 5)..])
                {
                    case "of another quarter":
                        fact.FiscalPeriod = SecFiscalPeriod.Q1;
                        break;
                    case "of another year":
                        fact.FiscalYear = 2012;
                        break;
                    case "of an earlier year":
                        fact.FiscalYear = 2010;
                        break;
                    case "from another document":
                        fact.DocumentId = Guid.NewGuid();
                        break;
                    default:
                        fact.Source = FinancialFactSource.ReportedStatement;
                        break;
                }
        }

        Read(EarlyQuarter, Change).Should().BeNull();
        Read(QuarterApart.Replace(NineMonths, ""), Change).Should().BeNull();
    }

    // A note of the annual report can stamp the comparative quarter with the report's own year.
    [Theory]
    [InlineData("2012 FY")]
    [InlineData("2011 FY")]
    [InlineData("2012 Q2")]
    [InlineData("2011 Q2")]
    public void Read_AnAnnualReportStampsTheExactQuarterItsOwnWay_StillProvesIt(string stamp)
    {
        var note = ExactQuarter
            .Replace("q2 10-Q 2011-08-05", "note 10-K 2012-02-24")
            .Replace("2011 Q2", stamp);

        Amount(Read(EarlyQuarter.Replace(ExactQuarter, note))).Should().Be(185_000m);
    }

    // Figures read off a statement table can follow other standards than the tagged year and quarters.
    [Fact]
    public void Read_NineMonthsComeFromAStatementTable_ProveNothing()
    {
        var rows = QuarterApart.Replace(ExactQuarter, "");
        Amount(Read(rows)).Should().Be(185_000m);

        Read(
                rows,
                facts =>
                    facts
                        .Where(f =>
                            f.Fact.PeriodEnd.DayNumber - f.Fact.PeriodStart.DayNumber == 272
                        )
                        .ToList()
                        .ForEach(f => f.Fact.Source = FinancialFactSource.ReportedStatement)
            )
            .Should()
            .BeNull();
    }

    // The quarter subtracted states its figures to the dollar. The rounding of the one it replaces explains nothing.
    [Theory]
    [InlineData(QuarterApart, "again", false)]
    [InlineData(EarlyQuarter, "again", false)]
    [InlineData(QuarterApart, "q2", true)]
    [InlineData(EarlyQuarter, "q2", true)]
    public void Read_NineMonthsMissTheQuarters_OnlyASubtractedFiguresPrecisionExplainsIt(
        string rows,
        string coarse,
        bool proves
    )
    {
        var reading = Read(
            rows.Replace("NII=330 NONII=135", "NII=330 NONII=136"),
            facts =>
            {
                foreach (var (tag, fact) in facts)
                    fact.Decimals =
                        tag == "NoninterestIncome" && fact.AccessionNumber == coarse ? -4 : 0;
            }
        );

        Amount(reading).Should().Be(proves ? 185_000m : null);
    }

    // Until a whole filing of the nine months agrees, one line of them leaves the quarters unproven. Then that
    // filing is part of the proof and dates it.
    [Theory]
    [InlineData(YearApart, "2013-05-03")]
    [InlineData(QuarterApart, "2013-05-03")]
    [InlineData(EarlyQuarter, "2013-05-03")]
    public void Read_NineMonthsAreCompletedLater_DateTheProofByThatFiling(string rows, string filed)
    {
        rows =
            rows.Replace(NineMonths, "q3 10-Q 2011-11-04 2011-01-01 2011-09-30 2011 Q3 NII=330\n")
            + NineMonths.Replace("q3 10-Q 2011-11-04", $"whole 10-Q {filed}")
            + NineMonths.Replace("q3 10-Q 2011-11-04", "repeat 10-Q 2014-05-02");

        Read(rows, day: "2013-05-02", scope: e => e.KnownOn(new(2013, 5, 2))).Should().BeNull();
        var reading = Read(rows);

        Amount(reading).Should().Be(185_000m);
        reading.BankPeriods.KnownFrom.Should().Be(DateOnly.Parse(filed));
        reading.BankPeriods.Evidence.Should().Contain(f => f.AccessionNumber == "whole");
    }
}
