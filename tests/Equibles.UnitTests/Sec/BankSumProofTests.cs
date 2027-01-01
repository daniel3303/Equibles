using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The proofs that keep a bank's quarter whose later filing moves one part of its sum, on the filings' own columns.
/// Every line a proof needs is then changed, turned, removed and doubled: each of these alone has to undo it.
/// </summary>
public class BankSumProofTests
{
    private static string Rows(string filings) =>
        (string)typeof(RecordedBankQuarters).GetField(filings).GetRawConstantValue();

    // The sum every reader shows for the period, from the parts and the proof the loader hands them.
    private static FinancialFact Shown(
        IReadOnlyCollection<(string Tag, FinancialFact Fact)> facts,
        string start,
        bool year = false
    )
    {
        List<FinancialFact> Of(string line)
        {
            var id = Guid.NewGuid();
            var own = facts
                .Where(f => f.Tag == RecordedBankQuarters.Tags[line])
                .Select(f => f.Fact)
                .ToList();
            own.ForEach(f => f.FinancialConceptId = id);
            return own;
        }
        var asked = facts
            .First(f =>
                f.Fact.PeriodStart == DateOnly.Parse(start)
                && f.Fact.FiscalPeriod == SecFiscalPeriod.FullYear == year
            )
            .Fact;
        var selected = asked.Restamped(asked.FiscalYear, asked.FiscalPeriod);
        selected.FinancialConceptId = BankTopLine.ConceptId;
        return new BankTopLineFacts.Components(Of("NII"), Of("NONII"), [])
            .With(BankSumProof.Of(facts))
            .Confirm(selected);
    }

    [Theory]
    [InlineData("AFTER=137810 COST=92624", true)]
    [InlineData("AFTER=137810", false)]
    [InlineData("COST=92624", false)]
    public void FeeOnly_RequiresTheSameStatementsBankLines(string support, bool withheld)
    {
        var facts = RecordedBankQuarters.Read(
            $"0000000001-22-000001 10-Q 2022-08-04 2021-04-01 2021-06-30 2021 Q2 NII=127554 FEE=9758 {support}"
        );
        var fee = facts.Single(f => f.Tag == RecordedBankQuarters.Tags["FEE"]);
        var proof = BankSumProof.Of(facts);
        var concept = new FinancialConceptAliases.ConceptRef(FactTaxonomy.UsGaap, fee.Tag);
        proof.WithholdsFee(fee.Fact, concept).Should().Be(withheld);
        fee.Fact.PeriodStart = fee.Fact.PeriodStart.AddMonths(3);
        fee.Fact.PeriodEnd = fee.Fact.PeriodEnd.AddMonths(3);
        proof.WithholdsFee(fee.Fact, concept).Should().BeFalse();
    }

    [Fact]
    public void ReportedComponentFactAnchor_ScreensCandidatesWithTheSameExactSpanWitnesses()
    {
        var facts = RecordedBankQuarters.Read(
            """
            0000000001-19-000001 10-Q 2019-05-01 2019-01-01 2019-03-31 2019 Q1 NII=33914 NONII=1101 ALT=15429 GROSS=40576 IE=6662 AFTER=34177 PROV2=-263 COST=31860 NI=14369 TAX=3377 REV=90
            0000000001-19-000002 10-Q 2019-08-01 2019-04-01 2019-06-30 2019 Q2 NII=36049 NONII=502 GROSS=43621 IE=7572 AFTER=35423 PROV2=626 COST=38876 NI=9598 TAX=2238 REV=93
            0000000001-20-000001 10-Q 2020-05-06 2020-01-01 2020-03-31 2020 Q2 NII=33914
            0000000001-21-000001 10-Q 2021-05-05 2020-01-01 2020-03-31 2020 Q1 NII=33914 NONII=1101 ALT=15429 GROSS=40576 IE=6662 AFTER=34177 PROV2=-263 COST=31860 NI=14369 TAX=3377 REV=91
            """
        );
        static RevenuePeriod SpanOf(FinancialFact fact) =>
            new(fact.EquityIssuerId, fact.Unit, fact.PeriodStart, fact.PeriodEnd);

        var all = BankSumProof.Of(facts);
        var candidates = facts.Where(f => f.Tag == "Revenues").Select(f => f.Fact).ToList();
        var anchored = facts
            .Where(f => f.Tag == BankSumProof.ReportedComponentFactAnchor)
            .Select(f => f.Fact.AccessionNumber)
            .ToHashSet();
        var spans = candidates
            .Where(f => anchored.Contains(f.AccessionNumber))
            .Select(SpanOf)
            .ToHashSet();
        var scoped = BankSumProof.Of(facts.Where(f => spans.Contains(SpanOf(f.Fact))));

        candidates
            .Where(all.WithholdsReportedComponent)
            .Select(f => f.Value)
            .Should()
            .Equal(90_000m);
        candidates
            .Where(f =>
                anchored.Contains(f.AccessionNumber) && scoped.WithholdsReportedComponent(f)
            )
            .Should()
            .Equal(candidates.Where(all.WithholdsReportedComponent));
        scoped.Sums.Should().BeEmpty();
        // Removing the earlier unanchored label would make the later comparative look like its own Q1.
        BankSumProof
            .Of(facts.Where(f => anchored.Contains(f.Fact.AccessionNumber)))
            .WithholdsReportedComponent(candidates[^1])
            .Should()
            .BeTrue();
    }

    [Theory]
    [InlineData(129612, 2655, 54941, 207_000, true)]
    [InlineData(129612, 2655, 54941, 129_611_999, false)]
    [InlineData(129612, 2655, 54941, -207_000, false)]
    [InlineData(-129612, 2655, 54941, 207_000, false)]
    [InlineData(129612, -2655, 54941, 207_000, false)]
    [InlineData(129612, 2655, -2000, 207_000, false)]
    public void HeldComponent_OnlyWithholdsASmallerPositiveHeadlineOfItsOwnFiling(
        int interest,
        int component,
        int pretax,
        int headline,
        bool withheld
    )
    {
        var facts = RecordedBankQuarters.Read(
            "0000000001-20-000001 10-K 2020-03-03 2018-01-01 2018-12-31 2018 FY "
                + $"NII={interest} NONII={component} AFTER=124164 PROV2=5448 COST=125977 PRETAX={pretax}"
        );
        var documentId = Guid.NewGuid();
        foreach (var (_, fact) in facts)
            fact.DocumentId = documentId;
        var candidate = facts[0].Fact.Restamped(2018, SecFiscalPeriod.FullYear);
        candidate.Value = headline;
        var filing = new PublishedIncomeStatement.SourceFiling(
            documentId,
            candidate.EquityIssuerId,
            candidate.AccessionNumber,
            candidate.Form,
            candidate.FiledDate,
            candidate.PeriodEnd
        );

        BankSumProof.Of(facts).WithholdsReportedComponent(candidate).Should().BeFalse();
        BankSumProof
            .OfWithOwnership(facts, [], signedFilings: [], heldFilings: [filing])
            .WithholdsReportedComponent(candidate)
            .Should()
            .Be(withheld);
        BankSumProof
            .OfWithOwnership(
                facts,
                [],
                signedFilings: [],
                heldFilings: [filing with { DocumentId = Guid.NewGuid() }]
            )
            .WithholdsReportedComponent(candidate)
            .Should()
            .BeFalse();
        BankSumProof
            .OfWithOwnership(
                facts,
                [],
                signedFilings: [],
                heldFilings: [filing with { FiledDate = filing.FiledDate.AddDays(1) }]
            )
            .WithholdsReportedComponent(candidate)
            .Should()
            .BeFalse();
    }

    // The later report proves what the figure is, whichever filing repeats it.
    [Theory]
    [InlineData("FEE=9758", 0, true)]
    [InlineData("FEE=9758", 1, true)]
    [InlineData("FEE=127555", 0, false)]
    [InlineData("FEE=9758", 5, false)]
    public void FeeOnly_AnEarlierFilingStatesItAlone_IsJudgedByThePeriodsBankLines(
        string alone,
        int shift,
        bool withheld
    )
    {
        var facts = RecordedBankQuarters.Read(
            $"""
            0000000001-21-000001 10-Q 2021-08-05 2021-04-01 2021-06-30 2021 Q2 {alone}
            0000000001-22-000001 10-Q 2022-08-04 2021-04-01 2021-06-30 2021 Q2 NII=127554 FEE=9758 AFTER=137810 COST=92624
            """
        );
        var fee = facts[0];
        fee.Fact.PeriodStart = fee.Fact.PeriodStart.AddDays(shift);

        BankSumProof
            .Of(facts)
            .WithholdsFee(
                fee.Fact,
                new FinancialConceptAliases.ConceptRef(FactTaxonomy.UsGaap, fee.Tag)
            )
            .Should()
            .Be(withheld);
    }

    [Fact]
    public void SplitQuarter_RequiresIndependentSupportAndCitesTheReportThatCompletesIt()
    {
        var facts = RecordedBankQuarters.Read(RecordedBankQuarters.SplitQuarter);
        var before = facts.FindAll(f => f.Fact.FiledDate < new DateOnly(2013, 3, 13));
        BankSumProof.Of(before).Sums.Should().BeEmpty();

        var shown = BankSumProof
            .Of(facts.AsEnumerable().Reverse())
            .Sums.Should()
            .ContainSingle()
            .Which;
        shown.Value.Should().Be(17_283_000m);
        shown.AccessionNumber.Should().Be("0000000001-13-000003");
        shown.FiledDate.Should().Be(new DateOnly(2013, 3, 13));
        shown.Form.Should().Be(DocumentType.TenK);
        shown.AsFirstFiled.Should().BeFalse();
    }

    [Theory]
    [InlineData("2011 Q2", false)]
    [InlineData("2012 Q2", false)]
    [InlineData("2012 Q2", true)]
    [InlineData("2012 FY", true)]
    public void SplitQuarter_AComparativeStampDoesNotTakeTheCurrentQuartersSlot(
        string comparativeStamp,
        bool reverse
    )
    {
        var facts = RecordedBankQuarters.Read(
            RecordedBankQuarters.SplitQuarterWithCurrent(comparativeStamp)
        );
        if (reverse)
            facts.Reverse();
        List<FinancialFact> Of(string line)
        {
            var id = Guid.NewGuid();
            var components = facts
                .Where(f => f.Tag == RecordedBankQuarters.Tags[line])
                .Select(f => f.Fact)
                .ToList();
            components.ForEach(f => f.FinancialConceptId = id);
            return components;
        }

        var bank = new BankTopLineFacts.Components(Of("NII"), Of("NONII"), []).With(
            BankSumProof.Of(facts)
        );
        var (folded, priority, withheld) = bank.Read(
            [],
            new Dictionary<Guid, int>(),
            new Dictionary<Guid, FinancialConceptAliases.ConceptRef>(),
            RevenueTotals.None
        );
        var (current, exclusions) = bank.WithoutContradicted(folded, withheld);
        var shown = FlowFactRows.PickWithDerivedQuarters(
            current,
            priority,
            true,
            ComparableRevenueTotals.None,
            [],
            [],
            null,
            yearsFromReports: false,
            withheld: exclusions
        );

        shown
            .OrderBy(f => f.FiscalYear)
            .Should()
            .SatisfyRespectively(
                comparative =>
                {
                    (comparative.FiscalYear, comparative.FiscalPeriod)
                        .Should()
                        .Be((2011, SecFiscalPeriod.Q2));
                    comparative.PeriodStart.Should().Be(new DateOnly(2011, 4, 1));
                    comparative.PeriodEnd.Should().Be(new DateOnly(2011, 6, 30));
                    comparative.Value.Should().Be(17_283_000m);
                    comparative.FiledDate.Should().Be(new DateOnly(2013, 3, 13));
                    comparative.AccessionNumber.Should().Be("0000000001-13-000003");
                    comparative.Form.Should().Be(DocumentType.TenK);
                },
                own =>
                {
                    (own.FiscalYear, own.FiscalPeriod).Should().Be((2012, SecFiscalPeriod.Q2));
                    own.PeriodStart.Should().Be(new DateOnly(2012, 4, 1));
                    own.PeriodEnd.Should().Be(new DateOnly(2012, 6, 30));
                    own.Value.Should().Be(18_000_000m);
                    own.FiledDate.Should().Be(new DateOnly(2012, 8, 7));
                    own.AccessionNumber.Should().Be("0000000001-12-000002");
                    own.Form.Should().Be(DocumentType.TenQ);
                }
            );
    }

    [Fact]
    public void SplitQuarter_AnEarlierAnnualDisclosureDoesNotSupplyTheFiscalStamp()
    {
        var facts = RecordedBankQuarters.Read(
            RecordedBankQuarters.SplitQuarterWithEarlierAnnualDisclosure()
        );
        var known = new DateOnly(2013, 3, 13);
        BankSumProof.Of(facts.FindAll(f => f.Fact.FiledDate < known)).Sums.Should().BeEmpty();

        var shown = BankSumProof
            .Of(facts.AsEnumerable().Reverse())
            .Sums.Should()
            .ContainSingle()
            .Which;
        (shown.FiscalYear, shown.FiscalPeriod).Should().Be((2011, SecFiscalPeriod.Q2));
        shown.PeriodStart.Should().Be(new DateOnly(2011, 4, 1));
        shown.PeriodEnd.Should().Be(new DateOnly(2011, 6, 30));
        shown.Value.Should().Be(17_283_000m);
        shown.FiledDate.Should().Be(known);
        shown.AccessionNumber.Should().Be("0000000001-13-000003");
        shown.Form.Should().Be(DocumentType.TenK);
    }

    [Fact]
    public void SplitQuarter_TheFiscalStampCanBeTheLastEvidenceToArrive()
    {
        var facts = RecordedBankQuarters.Read(
            """
            0000000001-11-000001 10-Q 2011-08-08 2011-04-01 2011-06-30 2011 FY NONII=3558 GROSS=18181 IE=4456 AFTER=11107 PROV2=2618 COST=10382 PRETAX=4283 NI=2615 TAX=1668
            0000000001-12-000001 10-K 2012-03-01 2011-04-01 2011-06-30 2011 FY NII=13725 GROSS=18181 PROV2=2618 PRETAX=4283 NI=2615
            0000000001-12-000002 10-Q 2012-08-07 2011-04-01 2011-06-30 2011 Q2 NONII=3558 GROSS=18181 IE=4456 AFTER=11107 PROV2=2618 COST=10382 PRETAX=4283 NI=2615 TAX=1668
            """
        );
        var known = new DateOnly(2012, 8, 7);
        BankSumProof.Of(facts.FindAll(f => f.Fact.FiledDate < known)).Sums.Should().BeEmpty();

        var shown = BankSumProof.Of(facts).Sums.Should().ContainSingle().Which;
        (shown.FiscalYear, shown.FiscalPeriod).Should().Be((2011, SecFiscalPeriod.Q2));
        shown.Value.Should().Be(17_283_000m);
        shown.FiledDate.Should().Be(known);
        shown.AccessionNumber.Should().Be("0000000001-12-000002");
        shown.Form.Should().Be(DocumentType.TenQ);
    }

    [Fact]
    public void SplitQuarter_KeepsTheEarlierReportsNoncalendarFiscalStamp()
    {
        var facts = RecordedBankQuarters.Read(
            RecordedBankQuarters
                .SplitQuarterWithCurrent("2012 Q2")
                .Replace(
                    "10-Q 2011-08-08 2011-04-01 2011-06-30 2011 Q2",
                    "10-Q 2011-08-08 2011-04-01 2011-06-30 2012 Q1"
                )
        );

        var shown = BankSumProof.Of(facts).Sums.Should().ContainSingle().Which;
        (shown.FiscalYear, shown.FiscalPeriod).Should().Be((2012, SecFiscalPeriod.Q1));
        shown.PeriodEnd.Should().Be(new DateOnly(2011, 6, 30));
        shown.Value.Should().Be(17_283_000m);
        shown.FiledDate.Should().Be(new DateOnly(2013, 3, 13));
    }

    [Fact]
    public void SplitQuarter_ConflictingFirstStampsLeaveThePeriodUnresolved()
    {
        var facts = RecordedBankQuarters.Read(RecordedBankQuarters.SplitQuarter);
        var first = RecordedBankQuarters.SplitQuarter.Split('\n')[0];
        facts.AddRange(
            RecordedBankQuarters.Read(
                first
                    .Replace("0000000001-11-000001", "0000000001-11-000002")
                    .Replace("2011 Q2", "2011 Q3")
            )
        );

        BankSumProof.Of(facts).Sums.Should().BeEmpty();
        facts.Reverse();
        BankSumProof.Of(facts).Sums.Should().BeEmpty();
    }

    [Theory]
    [InlineData("2012-04-01")]
    [InlineData("2012-05-01")]
    public void SplitQuarter_AnUnanchoredComparativeCannotBorrowTheReportsCurrentStamp(
        string currentStart
    )
    {
        var facts = RecordedBankQuarters
            .Read(
                RecordedBankQuarters
                    .SplitQuarterWithCurrent("2012 Q2")
                    .Replace("2012-04-01", currentStart)
            )
            .FindAll(f => f.Fact.FiledDate.Year != 2011);

        BankSumProof.Of(facts).Sums.Should().BeEmpty();
    }

    [Fact]
    public void SplitQuarter_AQuarterStampAloneCannotEstablishAShortSpan()
    {
        var facts = RecordedBankQuarters.Read(
            RecordedBankQuarters.SplitQuarter.Replace("2011-04-01", "2011-05-01")
        );

        BankSumProof.Of(facts).Sums.Should().BeEmpty();
    }

    // An annual report stamps its comparatives into its own year. Repeats change neither the day nor the quarter's name.
    [Theory]
    [InlineData("2013 FY", "", "2013-03-13")]
    [InlineData(
        "2011 Q2",
        "0000000001-14-000004 10-K 2014-03-12 2011-04-01 2011-06-30 2014 FY NII=13725 GROSS=18181 PROV2=2618 PRETAX=4283 NI=2615",
        "2013-03-13"
    )]
    [InlineData(
        "2011 Q2",
        "0000000001-13-000005 10-Q 2013-08-07 2011-04-01 2011-06-30 2011 Q2 NONII=3558 GROSS=18181 IE=4456 AFTER=11107 PROV2=2618 COST=10382 PRETAX=4283 NI=2615 TAX=1668",
        "2013-03-13"
    )]
    [InlineData(
        "2011 Q2",
        "0000000001-13-000005 10-Q 2013-08-07 2011-04-01 2011-06-30 2011 Q2 NONII=3559 GROSS=18181 IE=4456 AFTER=11107 PROV2=2618 COST=10383 PRETAX=4283 NI=2615 TAX=1668",
        "2013-08-07"
    )]
    public void SplitQuarter_IsDatedByTheFirstDayItsFiguresProveIt(
        string stamp,
        string later,
        string known
    )
    {
        var facts = RecordedBankQuarters.Read(
            RecordedBankQuarters.SplitQuarter.Replace(
                "10-K 2013-03-13 2011-04-01 2011-06-30 2011 Q2",
                $"10-K 2013-03-13 2011-04-01 2011-06-30 {stamp}"
            )
                + "\n"
                + later
        );
        var day = DateOnly.Parse(known);

        var shown = BankSumProof.Of(facts).Sums.Should().ContainSingle().Which;

        shown.FiledDate.Should().Be(day);
        (shown.FiscalYear, shown.FiscalPeriod).Should().Be((2011, SecFiscalPeriod.Q2));
        BankSumProof
            .Of(facts.FindAll(f => f.Fact.FiledDate < day))
            .Sums.Should()
            .NotContain(f => f.Value == shown.Value);
        BankSumProof
            .Of(facts.FindAll(f => f.Fact.FiledDate <= day))
            .Sums.Should()
            .ContainSingle(f => f.Value == shown.Value && f.FiledDate == day);
    }

    [Fact]
    public void SplitQuarter_EachIndependentLineIsRequiredAtItsExactAmount()
    {
        var facts = RecordedBankQuarters
            .Read(RecordedBankQuarters.SplitQuarter)
            .FindAll(f => f.Fact.FiledDate.Year != 2011);
        BankSumProof.Of(facts).Sums.Should().ContainSingle();
        foreach (var line in facts)
        {
            var without = facts.Where(f => !ReferenceEquals(f.Fact, line.Fact));
            BankSumProof.Of(without).Sums.Should().BeEmpty(line.Tag);
            line.Fact.Value++;
            BankSumProof.Of(facts).Sums.Should().BeEmpty(line.Tag);
            line.Fact.Value--;
        }
    }

    [Theory]
    [InlineData(0, "NII=13726")]
    [InlineData(-1, "GROSS=18180")]
    [InlineData(1, "PRETAX=4282")]
    [InlineData(1, "NI=2614")]
    [InlineData(-1, "NONII=3559")]
    public void SplitQuarter_CompetingColumnVetoesTheSplit(int shift, string change)
    {
        var facts = RecordedBankQuarters.Read(RecordedBankQuarters.SplitQuarter);
        var later = RecordedBankQuarters.Read(
            $"0000000001-13-000004 10-K/A 2013-03-15 2011-04-01 2011-06-30 2011 Q2 {change}"
        );
        later.Single().Fact.PeriodEnd = later.Single().Fact.PeriodEnd.AddDays(shift);
        BankSumProof.Of(facts.Concat(later)).Sums.Should().BeEmpty();
    }

    [Fact]
    public void SplitQuarter_ShiftedDatesCanCorroborateButCannotSupplyTheMissingTag()
    {
        var facts = RecordedBankQuarters.Read(RecordedBankQuarters.SplitQuarter);
        var other = facts.FindAll(f => f.Fact.FiledDate.Year == 2013);
        foreach (var (_, fact) in other)
            fact.PeriodStart = fact.PeriodStart.AddDays(-1);
        BankSumProof.Of(facts).Sums.Should().BeEmpty();
        facts.AddRange(RecordedBankQuarters.Read(RecordedBankQuarters.SplitQuarter));
        BankSumProof.Of(facts).Sums.Single().Value.Should().Be(17_283_000m);
    }

    [Theory]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-01-01", 557_999, "0000109380-13-000081")]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-04-01", 544_521, "0000109380-13-000081")]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-07-01", 591_637, "0000109380-13-000081")]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-10-01", 560_212, "0000109380-13-000081")]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorp),
        "2017-01-01",
        66_874,
        "0000719220-18-000018"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorp),
        "2017-04-01",
        72_835,
        "0000719220-18-000018"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorp),
        "2017-07-01",
        71_007,
        "0000719220-17-000067"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorp),
        "2017-10-01",
        70_478,
        "0000719220-18-000018"
    )]
    [InlineData(nameof(RecordedBankQuarters.Cvb), "2012-04-01", 65_252, "0001193125-12-347699")]
    [InlineData(nameof(RecordedBankQuarters.Cvb), "2012-10-01", null, null)]
    [InlineData(
        nameof(RecordedBankQuarters.Synovus),
        "2011-01-01",
        301_598,
        "0001445305-12-001656"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Synovus),
        "2011-04-01",
        298_810,
        "0001445305-12-002570"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Synovus),
        "2011-07-01",
        361_995,
        "0001445305-12-003605"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        "2012-01-01",
        46_390,
        "0001193125-14-063033"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        "2012-04-01",
        46_350,
        "0001193125-14-063033"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        "2012-07-01",
        48_541,
        "0001193125-14-063033"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        "2012-10-01",
        45_856,
        "0001193125-14-063033"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        "2013-04-01",
        47_463,
        "0001193125-13-313141"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        "2013-10-01",
        46_966,
        "0001193125-14-063033"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        "2010-04-01",
        104_439,
        "0001193125-10-179911"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        "2011-01-01",
        114_066,
        "0000936528-11-000005"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        "2008-10-01",
        392_156,
        "0001193125-10-261986",
        true
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        "2009-10-01",
        514_889,
        "0001193125-10-261986",
        true
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        "2010-10-01",
        442_872,
        "0000936528-13-000028",
        true
    )]
    [InlineData(nameof(RecordedBankQuarters.WilsonBank), "2020-01-01", null, null)]
    public void Of_TheFilingsProveTheSum_TakesItFromTheFilingThatDoes(
        string filings,
        string start,
        int? thousands,
        string accession,
        bool year = false
    )
    {
        var proven = Shown(RecordedBankQuarters.Read(Rows(filings)), start, year);

        (proven?.Value / 1_000m).Should().Be(thousands);
        proven?.AccessionNumber.Should().Be(accession);
        proven?.FinancialConceptId.Should().Be(BankTopLine.ConceptId);
    }

    [Theory]
    [InlineData(nameof(RecordedBankQuarters.Cvb), "2012-04-01", -6)]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-10-01", null)]
    [InlineData(nameof(RecordedBankQuarters.StBancorp), "2017-04-01", null)]
    public void Confirm_OnlyAProvenPairHasThePrecisionOfItsCoarserPart(
        string filings,
        string start,
        int? decimals
    )
    {
        var facts = RecordedBankQuarters.Read(Rows(filings));
        foreach (var (tag, fact) in facts)
            fact.Decimals = tag == RecordedBankQuarters.Tags["NONII"] ? -6 : -3;

        Shown(facts, start).Decimals.Should().Be(decimals);
    }

    // A starred line is the part the later filing moves: without it nothing contradicts the pair, which then stands.
    // Case, quarter proven, then the columns the proof reads: accession, first day, the lines it needs there.
    public static TheoryData<string, string, string, string, string> Needed =>
        new()
        {
            {
                "Zions",
                "2011-04-01",
                "0000109380-13-000081",
                "2011-04-01",
                "NII* GROSS COST PROV DOMESTIC PROFIT OTHER SALES IMPAIRMENT"
            },
            {
                "Zions",
                "2011-04-01",
                "0000109380-13-000081",
                "2011-07-01",
                "NII GROSS COST PROV DOMESTIC PROFIT OTHER SALES IMPAIRMENT"
            },
            {
                "Zions",
                "2011-04-01",
                "0000109380-13-000081",
                "2011-01-01/2011-12-31",
                "NII NONII GROSS COST PROV DOMESTIC TAX PROFIT"
            },
            {
                "StBancorp",
                "2017-04-01",
                "0000719220-18-000018",
                "2017-04-01",
                "NONII* GROSS IE AFTER COST PROV PRETAX3 GAINS"
            },
            { "Cvb", "2012-04-01", "0001193125-14-080427", "2012-04-01", "NI" },
            { "Cvb", "2012-04-01", "0001193125-14-080427", "2012-07-01", "NII" },
            { "Cvb", "2012-04-01", "0001193125-14-080427", "2012-01-01/2012-12-31", "NII" },
            {
                "Cvb",
                "2012-04-01",
                "0001193125-12-347699",
                "2012-04-01",
                "GROSS IE AFTER COST PRETAX NI"
            },
            {
                "WashingtonFederal",
                "2010-04-01",
                "0000936528-11-000016",
                "2010-04-01",
                "IE AFTER PROV"
            },
            {
                "WashingtonFederal",
                "2010-10-01/",
                "0000936528-13-000028",
                "2010-09-30/2011-09-30",
                "IE AFTER PROV COST PRETAX PROPERTY NONII"
            },
            {
                "StBancorpTwoYears",
                "2012-07-01",
                "0001193125-14-063033",
                "2012-07-01",
                "IE AFTER PROV COST PRETAX3 GAINS3 NONII*"
            },
            {
                "StBancorpTwoYears",
                "2012-10-01",
                "0001193125-14-063033",
                "2012-10-01",
                "IE AFTER PROV COST PRETAX3 NONII"
            },
        };

    [Theory]
    [MemberData(nameof(Needed))]
    public void Of_OneNeededLineIsChangedTurnedRemovedOrDoubled_ProvesNothing(
        string filings,
        string proven,
        string accession,
        string span,
        string lines
    )
    {
        var start = proven.TrimEnd('/');
        var year = proven.EndsWith('/');
        var sound = Shown(RecordedBankQuarters.Read(Rows(filings)), start, year).Value;
        var kept = new List<string>();
        foreach (var line in lines.Split(' '))
        foreach (var damage in new[] { "changed", "turned", "removed", "doubled" })
        {
            if (line.EndsWith('*') && damage == "removed")
                continue;
            var facts = Damaged(Rows(filings), accession, span, line.TrimEnd('*'), damage);
            if (Shown(facts, start, year)?.Value == sound)
                kept.Add($"{line} {damage}");
        }

        kept.Should().BeEmpty();
    }

    // One line fewer still leaves four shared ones, so only a line that disagrees with the other year undoes the block.
    [Theory]
    [InlineData("NII")]
    [InlineData("GROSS")]
    [InlineData("PROFIT")]
    [InlineData("PROV")]
    [InlineData("PRETAX")]
    public void Of_ALineOfAMisdatedBlockDisagreesWithTheOtherYear_ProvesNoQuarterOfIt(string line)
    {
        foreach (var damage in new[] { "changed", "turned", "doubled" })
            BankSumProof
                .Of(
                    Damaged(
                        RecordedBankQuarters.Synovus,
                        "0001445305-14-000721",
                        "2011-04-01",
                        line,
                        damage
                    )
                )
                .Sums.Should()
                .BeEmpty();
    }

    [Fact]
    public void Of_TheFilingStatesTheOtherYearsQuartersToo_IsNoMisdatedBlock()
    {
        const string misdated =
            "0001445305-14-000721 10-K 2014-02-28 2011-01-01 2011-03-31 2011 Q1";
        var row = RecordedBankQuarters
            .Synovus.Split('\n')
            .Single(line => line.StartsWith(misdated));

        BankSumProof
            .Of(
                RecordedBankQuarters.Read(
                    RecordedBankQuarters.Synovus
                        + "\n"
                        + row.Replace("2011-01-01 2011-03-31 2011", "2012-01-01 2012-03-31 2012")
                )
            )
            .Sums.Should()
            .BeEmpty();
    }

    // Both sides of the later statement can agree on another total: that is a restatement. So is a total that already
    // holds the gains, and a proof on other dates than the pair's proves nothing of its quarter.
    [Theory]
    [InlineData("GAINS=3617", "GAINS=4617", "COST=36597", "COST=37597")]
    [InlineData("NONII=12648", "NONII=17265", "COST=36597", "COST=37597")]
    [InlineData(
        "2017-04-01 2017-06-30 2017 Q2 NONII=12648",
        "2017-03-31 2017-06-30 2017 Q2 NONII=12648",
        "",
        ""
    )]
    public void Of_TheLaterFilingEarnsAnotherTotalOrDatesTheQuarterOtherwise_ProvesNothing(
        string line,
        string restated,
        string other,
        string otherRestated
    )
    {
        var rows = RecordedBankQuarters.StBancorp.Split('\n').ToList();
        var at = rows.FindIndex(row =>
            row.StartsWith("0000719220-18-000018") && row.Contains(" Q2 ")
        );
        rows[at] = rows[at].Replace(line, restated);
        if (other != "")
            rows[at] = rows[at].Replace(other, otherRestated);

        BankSumProof
            .Of(RecordedBankQuarters.Read(string.Join('\n', rows)))
            .Sums.Should()
            .NotContain(sum => sum.FiscalPeriod == SecFiscalPeriod.Q2);
    }

    [Fact]
    public void Of_ForeignOperationsEarnToo_DomesticPretaxIsNotTheCompanys()
    {
        var facts = RecordedBankQuarters.Read(RecordedBankQuarters.Zions);
        var year = facts.Single(f =>
            f.Tag == RecordedBankQuarters.Tags["DOMESTIC"]
            && f.Fact.FiscalPeriod == SecFiscalPeriod.FullYear
        );
        facts.Add(
            (
                "IncomeLossFromContinuingOperationsBeforeIncomeTaxesForeign",
                year.Fact.Restamped(2011, year.Fact.FiscalPeriod)
            )
        );

        BankSumProof.Of(facts).Sums.Should().BeEmpty();
    }

    // A tag known to hold interest income before interest expense is never shown as a sum, however little proves the
    // right one, and neither is the same figure in a report that leaves the arithmetic out.
    [Theory]
    [InlineData("COST")]
    [InlineData("PRETAX3")]
    [InlineData("NONII")]
    public void Confirm_NothingClosesOnAGrossTag_ShowsNoSum(string line)
    {
        foreach (var damage in new[] { "changed", "turned", "removed", "doubled" })
            Shown(
                    Damaged(
                        RecordedBankQuarters.StBancorpTwoYears,
                        "0001193125-14-063033",
                        "2012-10-01",
                        line,
                        damage
                    ),
                    "2012-10-01"
                )
                .Should()
                .BeNull($"{line} is {damage}");
    }

    // The tag stays as filed where the column says it is net after all, or states another interest income beside it.
    [Theory]
    [InlineData("GROSS=38921")]
    [InlineData("PROV2=8844")]
    public void HoldsGrossInterest_OtherEvidenceOfTheColumnDisagrees_IsFalse(string evidence)
    {
        var rows = RecordedBankQuarters.StBancorpTwoYears.Split('\n').ToList();
        rows.RemoveAll(row => !row.Contains("2012-10-01 2012-12-31"));
        var at = rows.FindIndex(row => row.StartsWith("0001193125-14-063033"));
        rows[at] += " " + evidence;
        var facts = RecordedBankQuarters.Read(string.Join('\n', rows));

        facts
            .Where(f => f.Tag == RecordedBankQuarters.Tags["NII"])
            .Should()
            .OnlyContain(f => !BankSumProof.Of(facts).HoldsGrossInterest(f.Fact));
    }

    // Property losses are never moved into income: the total is the income as tagged, whether the costs hold the loss
    // already or the tagged income does. Gains beside them leave no single place for either.
    [Theory]
    [InlineData("COST=136059", "COST=176109", 442_872)]
    [InlineData("NONII=25933", "NONII=-14117", 402_822)]
    [InlineData("PROPERTY=-40050", "PROPERTY=-40050 GAINS=40050", null)]
    public void Confirm_PropertyLossesOfAGrossYear_BelongToTheCostsAlone(
        string line,
        string changed,
        int? thousands
    )
    {
        var rows = RecordedBankQuarters.WashingtonFederal.Split('\n').ToList();
        var at = rows.FindIndex(row => row.StartsWith("0000936528-13-000028"));
        rows[at] = rows[at].Replace(line, changed);

        (
            Shown(
                RecordedBankQuarters.Read(string.Join('\n', rows)),
                "2010-10-01",
                year: true
            )?.Value / 1_000m
        )
            .Should()
            .Be(thousands);
    }

    // The day before the filing that proves a sum there is no proof, and no contradiction by it either.
    [Theory]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2013-02-27")]
    [InlineData(nameof(RecordedBankQuarters.StBancorp), "2018-02-28")]
    [InlineData(nameof(RecordedBankQuarters.Synovus), "2014-02-27")]
    public void Of_BeforeTheLaterFiling_ProvesNothing(string filings, string day)
    {
        var known = RecordedBankQuarters
            .Read(Rows(filings))
            .FindAll(f => f.Fact.FiledDate <= DateOnly.Parse(day));

        BankSumProof.Of(known).Sums.Should().BeEmpty();
    }

    private static List<(string Tag, FinancialFact Fact)> Damaged(
        string rows,
        string accession,
        string span,
        string line,
        string damage
    )
    {
        var facts = RecordedBankQuarters.Read(rows);
        var dates = span.Split('/').Select(DateOnly.Parse).ToArray();
        var at = facts.FindIndex(f =>
            f.Tag == RecordedBankQuarters.Tags[line]
            && f.Fact.AccessionNumber == accession
            && f.Fact.PeriodStart == dates[0]
            && (
                dates.Length > 1
                    ? f.Fact.PeriodEnd == dates[1]
                    : f.Fact.FiscalPeriod != SecFiscalPeriod.FullYear
            )
        );
        var fact = facts[at].Fact;
        switch (damage)
        {
            case "changed":
                fact.Value += 1_000m;
                break;
            case "turned":
                fact.Value = -fact.Value;
                break;
            case "removed":
                facts.RemoveAt(at);
                break;
            case "doubled":
                var again = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
                again.Value += 1_000m;
                facts.Add((facts[at].Tag, again));
                break;
        }
        return facts;
    }
}
