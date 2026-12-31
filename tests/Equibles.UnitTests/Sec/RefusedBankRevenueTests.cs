using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// What a bank's revenue tag may stand for beside a sum its filings refuse. The bank lines are Washington Federal's,
/// whose 10-K for 2011 tags interest income as net; it tagged no revenue, so every revenue figure here is made up.
/// </summary>
public class RefusedBankRevenueTests
{
    // Without its costs and pre-tax income, the filing proves its net interest income and no total.
    private const string Refused =
        "0001200836-11-000020 10-K 2011-11-18 2009-10-01 2010-09-30 2010 FY "
        + "NII=663560 NONII=120430 IE=269101 AFTER=214550 PROV2=179909";

    private const string FirstReport =
        "0001193125-10-261986 10-K 2010-11-16 2009-10-01 2010-09-30 2010 FY "
        + "NII=394459 NONII=120430 GROSS=663560 IE=269101 AFTER=214550 PROV2=179909";

    // The same total with ten million between its two lines moved, as a later report can reclassify them.
    private const string FirstReportOnAnotherSplit =
        "0001193125-10-261986 10-K 2010-11-16 2009-10-01 2010-09-30 2010 FY "
        + "NII=384459 NONII=130430 GROSS=653560 IE=269101 AFTER=204550 PROV2=179909";

    [Theory]
    // Net interest and noninterest income, and the same before interest expense.
    [InlineData(514889, BankRevenueBasis.Net)]
    [InlineData(783990, BankRevenueBasis.BeforeInterest)]
    // A thousand off, with no precision stated. No size makes a figure a whole, nor does a round one near it.
    [InlineData(514890, null)]
    [InlineData(514000, null)]
    [InlineData(500000, null)]
    [InlineData(600000, null)]
    [InlineData(900000, null)]
    // Income after the provision is a total of its own and no standard revenue.
    [InlineData(334980, null)]
    // Below net interest income, yet above another total of the column.
    [InlineData(350000, null)]
    // One line each: net, gross and after-provision interest, noninterest income.
    [InlineData(394459, null, true)]
    [InlineData(663560, null, true)]
    [InlineData(214550, null, true)]
    [InlineData(120430, null, true)]
    // Less than a line every total of the column holds.
    [InlineData(50000, null, true)]
    [InlineData(-50000, null)]
    [InlineData(0, null)]
    public void OwnColumn_AloneSaysWhatTheTagHolds(
        int tagged,
        BankRevenueBasis? basis,
        bool isPart = false
    )
    {
        var (proof, revenue) = Read($"{Refused} REV={tagged}");

        proof.RefusesRevenueOf(revenue[0]).Should().BeTrue();
        Withheld(proof, revenue).Should().HaveCount(basis == null ? 1 : 0);
        proof.WithholdsReportedComponent(revenue[0]).Should().Be(isPart);
        proof.StatedAnnualBasis(revenue[0], Tags).Should().Be(basis);
    }

    // A loss takes the total below the interest line, so a figure under that line can still be the whole.
    [Theory]
    [InlineData(-20000, 374459, true, false)]
    [InlineData(-20000, 394459, false, true)]
    [InlineData(-20000, 100000, false, false)]
    // The loss cancels interest expense: the total before it and net interest income are one amount.
    [InlineData(-269101, 394459, false, false)]
    // The loss exceeds net interest income.
    [InlineData(-400000, -5541, true, false)]
    // Nothing beside interest: the line is the total.
    [InlineData(0, 394459, true, false)]
    public void ALoss_LeavesOnlyWhatTheColumnAddsUpTo(
        int noninterest,
        int tagged,
        bool stands,
        bool isPart
    )
    {
        var (proof, revenue) = Read(
            Refused.Replace("NONII=120430", $"NONII={noninterest}") + $" REV={tagged}"
        );

        Withheld(proof, revenue).Should().HaveCount(stands ? 0 : 1);
        proof.WithholdsReportedComponent(revenue[0]).Should().Be(isPart);
    }

    // The 10-K for 2012 states two provisions, and one of them reconciles the two routes to net interest income.
    [Theory]
    [InlineData(442872, true)]
    [InlineData(443625, false)]
    public void TwoProvisions_TheOneThatReconcilesSettlesTheNetLine(int tagged, bool stands)
    {
        var (proof, revenue) = Read(
            "0000936528-12-000053 10-K 2012-11-21 2010-09-30 2011-09-30 2011 FY "
                + $"NII=644635 NONII=25933 IE=227696 AFTER=323835 PROV=93104 PROV2=92351 REV={tagged}"
        );

        Withheld(proof, revenue).Should().HaveCount(stands ? 0 : 1);
    }

    // S&T's 10-K for 2012 tags the quarter's interest income as net, which only the next one's lines show. Its own
    // column has one route to the net figure, so its total stays unproven and is never called a part.
    [Theory]
    [InlineData(45550)]
    [InlineData(51369)]
    [InlineData(10000)]
    public void ARepeatWithoutItsOwnProof_IsUnprovenAndNoPart(int tagged)
    {
        const string repeat =
            "0001193125-13-072185 10-K 2013-02-25 2012-01-01 2012-03-31 2012 Q1 NII=39140 NONII=12229 IE=5819";
        const string proving =
            "0001193125-14-063033 10-K 2014-02-21 2012-01-01 2012-03-31 2012 Q1 NII=39140 NONII=12229 IE=5819 AFTER=24049 PROV2=9272";

        var (before, known) = Read($"{repeat} REV={tagged}");
        Withheld(before, known).Should().BeEmpty();

        var (proof, revenue) = Read($"{repeat} REV={tagged}\n{proving}");
        Withheld(proof, revenue).Should().ContainSingle();
        proof.WithholdsReportedComponent(revenue[0]).Should().BeFalse();
    }

    // Neither the lines of another filing nor those of a period dated a day apart speak for a figure.
    [Theory]
    [InlineData("0000000001-12-000001 10-K 2012-11-21 2009-10-01 2010-09-30 2010 FY REV=514889", 1)]
    [InlineData("0000000001-12-000001 10-K 2012-11-21 2009-09-30 2010-09-30 2010 FY REV=50000", 0)]
    [InlineData("0000000001-12-000001 10-K 2012-11-21 2010-10-01 2011-09-30 2011 FY REV=50000", 0)]
    public void AnotherColumn_IsJudgedByItsOwnLinesAndDates(string alone, int unproven)
    {
        var (proof, revenue) = Read($"{Refused}\n{alone}");

        Withheld(proof, revenue).Should().HaveCount(unproven);
        proof.WithholdsReportedComponent(revenue[0]).Should().BeFalse();
    }

    // The first report proves its total. Another tag, though later, says nothing against it. Later lines at another
    // total do.
    [Theory]
    [InlineData(FirstReportOnAnotherSplit, "NONII=120430", 50000, false)]
    [InlineData(FirstReportOnAnotherSplit, "NONII=120430", 600000, false)]
    [InlineData(FirstReport, "NONII=130430", 600000, true)]
    public void AnEarlierWhole_StandsUntilLaterLinesDisagree(
        string first,
        string laterNoninterest,
        int laterTag,
        bool isSuperseded
    )
    {
        var later = Refused.Replace("NONII=120430", laterNoninterest) + $" REV={laterTag}";
        var (proof, revenue) = Read($"{first} REV=514889\n{later}");

        Withheld(proof, revenue)
            .Select(f => f.Value / 1_000m)
            .Should()
            .BeEquivalentTo(isSuperseded ? new[] { 514889m, laterTag } : [laterTag]);
    }

    // The later lines confirm the first report's two parts, so the period keeps its sum. A tag in the later filing still
    // has no usable sum beside it and needs its own proof. One in a filing with a sound pair is the fold's to compare.
    [Theory]
    [InlineData("", " REV=600000", true)]
    [InlineData("", " REV=514889", false)]
    [InlineData(" REV=600000", "", false)]
    public void AConfirmedSum_OnlyTheMistaggedFilingsFigureNeedsProof(
        string firstTag,
        string laterTag,
        bool isUnproven
    )
    {
        var (proof, revenue) = Read($"{FirstReport}{firstTag}\n{Refused}{laterTag}");

        proof.Refused.Should().BeEmpty();
        Withheld(proof, revenue).Should().HaveCount(isUnproven ? 1 : 0);
    }

    // The part, or the total after the provision, is proven on the day it is filed. Whether an unexplained figure may stand is the current reading's
    // question alone, which a later filing can decide.
    [Theory]
    [InlineData(50000, false, false)]
    [InlineData(334980, false, false)]
    [InlineData(900000, false, true)]
    [InlineData(514889, true, true)]
    [InlineData(783990, true, true)]
    public void Read_TheOriginalReading_LeavesOutOnlyAProvenPart(
        int tagged,
        bool inCurrent,
        bool inOriginal
    )
    {
        var facts = RecordedBankQuarters.Read($"{Refused} REV={tagged}");
        var (bank, ids) = Bank(facts);

        List<FinancialFact> Reading(bool original) =>
            bank.Read(
                Of(facts, "REV"),
                ids,
                ids.Keys.ToDictionary(id => id, _ => Revenues),
                RevenueTotals.None,
                original
            ).Facts;

        Reading(original: false).Should().HaveCount(inCurrent ? 1 : 0);
        Reading(original: true).Should().HaveCount(inOriginal ? 1 : 0);
    }

    // The year's only tag is unproven. It must not choose the measure of the year: its quarters still show their sums.
    [Fact]
    public void Read_AnUnprovenYear_LeavesItsQuartersOnTheBankSum()
    {
        var facts = RecordedBankQuarters.Read(
            $"""
            0000936528-11-000005 10-Q 2011-05-10 2010-01-01 2010-03-31 2010 Q2 NII=97040 NONII=91054
            {Refused} REV=600000
            """
        );
        var (bank, ids) = Bank(facts);

        var (read, _, withheld) = bank.Read(
            Of(facts, "REV"),
            ids,
            ids.Keys.ToDictionary(id => id, _ => Revenues),
            RevenueTotals.None
        );

        read.Should().ContainSingle().Which.Value.Should().Be(188_094_000m);
        withheld.Years.Should().ContainSingle().Which.Value.Should().Be(600_000_000m);
    }

    // A total beside a mistagged net line keeps its measure, so no growth rate compares it with a net year.
    [Fact]
    public void ReadAnnualBasis_ATotalBesideTheRefusedSum_KeepsItsMeasure()
    {
        var facts = RecordedBankQuarters.Read($"{Refused} REV=783990");

        Bank(facts)
            .Bank.ReadAnnualBasis(
                new Dictionary<Guid, FinancialConceptAliases.ConceptRef>
                {
                    [Of(facts, "REV")[0].FinancialConceptId] = Revenues,
                }
            )(Of(facts, "REV")[0])
            .Should()
            .Be(BankRevenueBasis.BeforeInterest);
    }

    // The name of a tag can rule a measure out. One the caller does not know rules nothing in.
    [Theory]
    [InlineData("Revenues", 783990, true)]
    [InlineData("RevenuesNetOfInterestExpense", 783990, false)]
    [InlineData(null, 783990, false)]
    [InlineData("RevenuesNetOfInterestExpense", 514889, true)]
    [InlineData(null, 514889, true)]
    public void TheTagsName_LimitsTheMeasure(string tag, int tagged, bool stands)
    {
        var (proof, revenue) = Read($"{Refused} REV={tagged}");
        var tags = new Dictionary<Guid, FinancialConceptAliases.ConceptRef>();
        if (tag != null)
            tags[Guid.Empty] = new(FactTaxonomy.UsGaap, tag);

        proof.WithholdsRevenue(revenue[0], tags).Should().Be(!stands);
    }

    // The same accession can carry two documents, or a table read off the statement. Neither speaks for the other.
    [Theory]
    [InlineData("none", true)]
    [InlineData("same document", true)]
    [InlineData("tag in another document", false)]
    [InlineData("line in another document", false)]
    [InlineData("tag from a statement table", false)]
    public void OwnColumn_IsOneStatementOfOneDocument(string difference, bool stands)
    {
        var facts = RecordedBankQuarters.Read($"{Refused} REV=514889");
        var (document, other) = (Guid.NewGuid(), Guid.NewGuid());
        if (difference != "none")
            facts.ForEach(f => f.Fact.DocumentId = document);
        if (difference == "tag in another document")
            Of(facts, "REV")[0].DocumentId = other;
        if (difference == "line in another document")
            Of(facts, "NONII")[0].DocumentId = other;
        if (difference == "tag from a statement table")
            Of(facts, "REV")[0].Source = FinancialFactSource.ReportedStatement;

        BankSumProof.Of(facts).WithholdsRevenue(Of(facts, "REV")[0], Tags).Should().Be(!stands);
    }

    // However many steps back it is, a figure that cannot stand takes down what is worked out from it.
    [Fact]
    public void AWorkedOutFigure_FallsWithAnyFigureItComesFrom()
    {
        var (proof, revenue) = Read($"{Refused} REV=600000");
        FinancialFact From(params FinancialFact[] sources) =>
            new()
            {
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2010, 7, 1),
                PeriodEnd = new DateOnly(2010, 9, 30),
                Value = 1m,
                WorkedOutFrom = sources,
            };
        var sound = RecordedBankQuarters
            .Read("0000000001-10-000001 10-Q 2010-08-06 2009-10-01 2010-06-30 2010 Q3 REV=300000")[
                0
            ]
            .Fact;

        proof.WithholdsRevenue(From(sound), Tags).Should().BeFalse();
        proof.WithholdsRevenue(From(revenue[0], sound), Tags).Should().BeTrue();
        proof.WithholdsRevenue(From(sound, From(sound, From(revenue[0]))), Tags).Should().BeTrue();
    }

    // An ordinary bank's proof holds nothing, so no reader judges its revenue again.
    [Fact]
    public void AnOrdinaryBank_IsNeverJudged()
    {
        var (proof, revenue) = Read($"{FirstReport} REV=50000");

        proof.RefusesRevenueOf(revenue[0]).Should().BeFalse();
        Withheld(proof, revenue).Should().BeEmpty();
        proof.WithholdsReportedComponent(revenue[0]).Should().BeFalse();
    }

    private static readonly FinancialConceptAliases.ConceptRef Revenues = new(
        FactTaxonomy.UsGaap,
        "Revenues"
    );

    // The recorded facts carry no concept of their own.
    private static readonly Dictionary<Guid, FinancialConceptAliases.ConceptRef> Tags = new()
    {
        [Guid.Empty] = Revenues,
    };

    private static List<FinancialFact> Withheld(BankSumProof proof, List<FinancialFact> revenue) =>
        revenue.FindAll(f => proof.WithholdsRevenue(f, Tags));

    private static (BankSumProof Proof, List<FinancialFact> Revenue) Read(string rows)
    {
        var facts = RecordedBankQuarters.Read(rows);
        return (BankSumProof.Of(facts), Of(facts, "REV"));
    }

    private static List<FinancialFact> Of(
        List<(string Tag, FinancialFact Fact)> facts,
        string line
    ) => facts.Where(f => f.Tag == RecordedBankQuarters.Tags[line]).Select(f => f.Fact).ToList();

    private static (BankTopLineFacts.Components Bank, Dictionary<Guid, int> Revenue) Bank(
        List<(string Tag, FinancialFact Fact)> facts
    )
    {
        foreach (var line in facts.GroupBy(f => f.Tag))
        {
            var id = Guid.NewGuid();
            foreach (var (_, fact) in line)
                fact.FinancialConceptId = id;
        }
        var bank = new BankTopLineFacts.Components(
            Of(facts, "NII"),
            Of(facts, "NONII"),
            Of(facts, "IE")
        ).With(BankSumProof.Of(facts));
        return (
            bank,
            Of(facts, "REV")
                .Select(f => f.FinancialConceptId)
                .Distinct()
                .ToDictionary(id => id, _ => 0)
        );
    }
}
