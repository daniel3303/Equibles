using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The revenue alias folds in a bank's net interest plus noninterest income. Figures are Zions'
/// filings in millions: its Revenues tag is a fee slice (Q2 2026: 182 against 677 + 460), so the
/// sum outranks it; a line equal to the sum, or a broader line above it, keeps every period; a
/// line that states the sum on another basis gives way to it; a period only one component states
/// keeps revenue; a bank with no revenue tag reads the sum.
/// </summary>
public class BankTopLineFoldTests
{
    private static readonly Guid Revenues = Guid.NewGuid();
    private static readonly Guid ContractRevenue = Guid.NewGuid();
    private static readonly Guid NetInterest = Guid.NewGuid();
    private static readonly Guid Noninterest = Guid.NewGuid();

    private static readonly Dictionary<Guid, int> RevenuePriority = new()
    {
        [Revenues] = 0,
        [ContractRevenue] = 3,
    };

    private static readonly Dictionary<Guid, FinancialConceptAliases.ConceptRef> FeeConcepts = new()
    {
        [ContractRevenue] = new(
            FactTaxonomy.UsGaap,
            "RevenueFromContractWithCustomerIncludingAssessedTax"
        ),
    };

    private const string Q1Filing = "0000109380-26-000083";
    private const string Q2Filing = "0000109380-26-000111";
    private const string AnnualFiling = "0000109380-26-000046";

    private static FinancialFact Fact(
        Guid concept,
        decimal millions,
        string accession,
        SecFiscalPeriod period,
        DateOnly start,
        DateOnly end,
        DateOnly filed
    ) =>
        new()
        {
            FinancialConceptId = concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = millions * 1_000_000m,
            FiscalYear = period == SecFiscalPeriod.FullYear ? 2025 : 2026,
            FiscalPeriod = period,
            Form = period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
            FiledDate = filed,
            AccessionNumber = accession,
        };

    private static FinancialFact Q1(Guid concept, decimal millions) =>
        Fact(
            concept,
            millions,
            Q1Filing,
            SecFiscalPeriod.Q1,
            new DateOnly(2026, 1, 1),
            new DateOnly(2026, 3, 31),
            new DateOnly(2026, 5, 7)
        );

    private static FinancialFact Q2(Guid concept, decimal millions) =>
        Fact(
            concept,
            millions,
            Q2Filing,
            SecFiscalPeriod.Q2,
            new DateOnly(2026, 4, 1),
            new DateOnly(2026, 6, 30),
            new DateOnly(2026, 8, 6)
        );

    private static FinancialFact Year(Guid concept, decimal millions) =>
        Fact(
            concept,
            millions,
            AnnualFiling,
            SecFiscalPeriod.FullYear,
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 12, 31),
            new DateOnly(2026, 2, 24)
        );

    // The per-period pick every series applies after the fold.
    private static Dictionary<SecFiscalPeriod, decimal> PickMillions(
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> netInterest,
        IReadOnlyCollection<FinancialFact> noninterest
    )
    {
        var (facts, priority) = BankTopLine.Fold(
            revenue,
            netInterest,
            noninterest,
            RevenuePriority
        );
        return facts
            .GroupBy(f => (f.FiscalYear, f.FiscalPeriod))
            .Select(g => FinancialFactSeriesShaper.PickBestFact(g, priority))
            .ToDictionary(f => f.FiscalPeriod, f => f.Value / 1_000_000m);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(1, 0, true)]
    [InlineData(1, 1, false)]
    [InlineData(100, 100, false)]
    public void Read_AnnualOnlyTag_KeepsInterimsOnItsOwnBasis(
        int excessThousands,
        int expenseThousands,
        bool supported
    )
    {
        var annual = Year(Revenues, 4_331.201m + excessThousands / 1_000m);
        var bank = new BankTopLineFacts.Components(
            [Year(NetInterest, 1_005.501m), PriorFirst(NetInterest, 245.7m)],
            [Year(Noninterest, 3_325.7m), PriorFirst(Noninterest, 794.8m)],
            [Year(Guid.NewGuid(), expenseThousands / 1_000m)]
        );
        // A later year starts reporting only a revenue slice.
        bank.NetInterestIncome.Add(Q1(NetInterest, 662m));
        bank.NoninterestIncome.Add(Q1(Noninterest, 187m));
        var (facts, priority, _) = bank.Read(
            [annual, Q1(Revenues, 172m)],
            RevenuePriority,
            FeeConcepts,
            RevenueTotals.None
        );
        var shown = FlowFactRows.Pick(facts, priority, false, null, yearsFromReports: false);
        var total = shown.Single(f =>
            f.FiscalYear == 2025 && f.FiscalPeriod == SecFiscalPeriod.FullYear
        );
        total.Value.Should().Be(supported ? 4_331_201_000m : annual.Value);
        shown.Single(f => f.FiscalYear == 2026).Value.Should().Be(849_000_000m);
        var prior = shown.SingleOrDefault(f =>
            f.FiscalYear == 2025 && f.FiscalPeriod == SecFiscalPeriod.Q1
        );
        (prior?.Value).Should().Be(supported ? 1_040_500_000m : null);
    }

    [Fact]
    public void Read_AnnualTotalIsTheSum_ANewerSliceLeavesTheYearsQuartersAlone()
    {
        // M&T Bank's first 10-K for 2011 starts the year on December 31, and only a later one tags revenue.
        var annual = Year(Revenues, 3_972.668m);
        var bank = new BankTopLineFacts.Components(
            [Year(NetInterest, 2_389.756m), PriorFirst(NetInterest, 568.804m)],
            [Year(Noninterest, 1_582.912m), PriorFirst(Noninterest, 314.42m)],
            []
        );
        foreach (var part in new[] { bank.NetInterestIncome, bank.NoninterestIncome })
        {
            var first = Year(part[0].FinancialConceptId, part[0].Value / 1_000_000m);
            first.AccessionNumber = Q2Filing;
            first.PeriodStart = first.PeriodStart.AddDays(-1);
            part.Add(first);
        }
        bank.NetInterestIncome.Add(Q1(NetInterest, 662m));
        bank.NoninterestIncome.Add(Q1(Noninterest, 187m));

        var (facts, priority, _) = bank.Read(
            [annual, Q1(Revenues, 172m)],
            RevenuePriority,
            FeeConcepts,
            RevenueTotals.None
        );

        FlowFactRows
            .Pick(facts, priority, false, null, yearsFromReports: false)
            .Single(f => f.FiscalYear == 2025 && f.FiscalPeriod == SecFiscalPeriod.Q1)
            .Value.Should()
            .Be(883_224_000m);
    }

    // Sums of a thousandth of the year are stated in another scale, whichever of the two is wrong.
    [Theory]
    [InlineData(0.01, 0.02, 0.015, 0.03, 0.02, 0.04, false)]
    [InlineData(10_000, 15_000, 20_000, 30_000, 30_000, 45_000, false)]
    [InlineData(10, 15, 20, 30, 30, 45, true)]
    public void Read_AnnualProof_RefusesInterimsOnAnotherScale(
        decimal q1Interest,
        decimal q1Other,
        decimal halfInterest,
        decimal halfOther,
        decimal nineInterest,
        decimal nineOther,
        bool supported
    )
    {
        var bank = new BankTopLineFacts.Components(
            [
                Year(NetInterest, 40m),
                Interim(NetInterest, q1Interest, 1),
                Interim(NetInterest, halfInterest, 2),
                Interim(NetInterest, nineInterest, 3),
            ],
            [
                Year(Noninterest, 60m),
                Interim(Noninterest, q1Other, 1),
                Interim(Noninterest, halfOther, 2),
                Interim(Noninterest, nineOther, 3),
            ],
            []
        );

        var shown = History(bank, Year(Revenues, 100m));

        shown.Should().HaveCount(supported ? 5 : 1);
        if (supported)
            shown[SecFiscalPeriod.Q4].Should().Be(25m);
    }

    // 50,000,000 ends in zeros, but its own filing states the parts to the thousand.
    [Theory]
    [InlineData(50, false)]
    [InlineData(50.4, true)]
    [InlineData(50.401, true)]
    [InlineData(50.402, false)]
    public void Read_AnnualProof_AFiledTotalAgreesOnlyWithinItsPartsRounding(
        decimal half,
        bool supported
    )
    {
        var bank = new BankTopLineFacts.Components(
            [
                Year(NetInterest, 80m),
                Interim(NetInterest, 20m, 1),
                Interim(NetInterest, 40.183m, 2),
            ],
            [Year(Noninterest, 20m), Interim(Noninterest, 5m, 1), Interim(Noninterest, 10.217m, 2)],
            []
        );

        var shown = History(bank, Year(Revenues, 100m), Interim(Revenues, half, 2));

        shown.ContainsKey(SecFiscalPeriod.Q1).Should().Be(supported);
        if (!supported)
            shown.Values.Should().NotContain(25.4m);
    }

    // A later annual report stamps the year it restates into its own.
    [Theory]
    [InlineData(100, true)]
    [InlineData(90, false)]
    public void Read_AnnualProof_ALaterReportUnderAnotherStampRestatesTheYear(
        decimal later,
        bool supported
    )
    {
        var bank = new BankTopLineFacts.Components(
            [
                Year(NetInterest, 60m),
                Interim(NetInterest, 15m, 1, quarter: true),
                Interim(NetInterest, 15m, 2, quarter: true),
                Interim(NetInterest, 15m, 3, quarter: true),
            ],
            [
                Year(Noninterest, 40m),
                Interim(Noninterest, 10m, 1, quarter: true),
                Interim(Noninterest, 10m, 2, quarter: true),
                Interim(Noninterest, 10m, 3, quarter: true),
            ],
            []
        );
        var restated = Year(ContractRevenue, later);
        restated.FiscalYear = 2026;
        restated.FiledDate = new DateOnly(2027, 2, 24);
        restated.AccessionNumber = "0000109380-27-000040";

        var shown = History(bank, Year(Revenues, 100m), restated);

        shown.ContainsKey(SecFiscalPeriod.Q4).Should().Be(supported);
        shown.ContainsKey(SecFiscalPeriod.Q1).Should().Be(supported);
    }

    // The fiscal year 2025 as the history shows it, in millions.
    private static Dictionary<SecFiscalPeriod, decimal> History(
        BankTopLineFacts.Components bank,
        params FinancialFact[] revenue
    )
    {
        var (facts, priority, withheld) = bank.Read(
            revenue,
            RevenuePriority,
            new Dictionary<Guid, FinancialConceptAliases.ConceptRef>(),
            RevenueTotals.None
        );
        return FlowFactRows
            .PickWithDerivedQuarters(
                facts,
                priority,
                true,
                ComparableRevenueTotals.None,
                revenue,
                new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
                null,
                yearsFromReports: false,
                withheld: withheld
            )
            .Where(f => f.FiscalYear == 2025)
            .ToDictionary(f => f.FiscalPeriod, f => f.Value / 1_000_000m);
    }

    // The first quarters of 2025, year to date or each alone, from that quarter's own report.
    private static FinancialFact Interim(
        Guid concept,
        decimal millions,
        int quarters,
        bool quarter = false
    )
    {
        var end = new DateOnly(2025, quarters * 3, 1).AddMonths(1).AddDays(-1);
        var fact = Fact(
            concept,
            millions,
            $"0000109380-25-00000{quarters}",
            quarters switch
            {
                1 => SecFiscalPeriod.Q1,
                2 => SecFiscalPeriod.Q2,
                _ => SecFiscalPeriod.Q3,
            },
            new DateOnly(2025, quarter ? quarters * 3 - 2 : 1, 1),
            end,
            end.AddDays(38)
        );
        fact.FiscalYear = 2025;
        return fact;
    }

    private static FinancialFact PriorFirst(Guid concept, decimal millions)
    {
        var fact = Q1(concept, millions);
        fact.PeriodStart = fact.PeriodStart.AddYears(-1);
        fact.PeriodEnd = fact.PeriodEnd.AddYears(-1);
        fact.FiledDate = fact.FiledDate.AddYears(-1);
        fact.FiscalYear--;
        return fact;
    }

    [Theory]
    [InlineData("accession")]
    [InlineData("date")]
    [InlineData("span")]
    [InlineData("conflict")]
    [InlineData("currency")]
    [InlineData("interim")]
    public void Read_AnnualProofNeedsOneUncontestedFiling(string mismatch)
    {
        var annual = Year(Revenues, 4_331.2m);
        var other = Year(Noninterest, 3_325.7m);
        var bank = new BankTopLineFacts.Components(
            [Year(NetInterest, 1_005.5m), PriorFirst(NetInterest, 245.7m)],
            [other, PriorFirst(Noninterest, 794.8m)],
            []
        );
        switch (mismatch)
        {
            case "accession":
                other.AccessionNumber = Q2Filing;
                break;
            case "date":
                other.FiledDate = other.FiledDate.AddDays(1);
                break;
            case "span":
                other.PeriodEnd = other.PeriodEnd.AddDays(-1);
                break;
            case "conflict":
                bank.NoninterestIncome.Add(Year(Noninterest, 3_300m));
                break;
            case "currency":
                other.Unit = "CAD";
                break;
            case "interim":
                var shifted = PriorFirst(NetInterest, 250m);
                shifted.PeriodEnd = shifted.PeriodEnd.AddDays(-1);
                var paired = PriorFirst(Noninterest, 794.8m);
                paired.PeriodEnd = shifted.PeriodEnd;
                bank.NetInterestIncome.Add(shifted);
                bank.NoninterestIncome.Add(paired);
                break;
        }
        var (facts, _, _) = bank.Read([annual], RevenuePriority, FeeConcepts, RevenueTotals.None);
        facts.Should().Equal(annual);
    }

    [Fact]
    public void WithheldFee_DoesNotReturnAsADerivedQuarterOrAnOlderComparative()
    {
        var fee = Q1(ContractRevenue, 1.794m);
        var earlier = Q1(ContractRevenue, 2.877m);
        earlier.PeriodStart = earlier.PeriodStart.AddYears(-1);
        earlier.PeriodEnd = earlier.PeriodEnd.AddYears(-1);
        var derived = Q1(Revenues, 39.490m);
        derived.Form = null;
        derived.AccessionNumber = null;
        var total = Q1(Revenues, 39.490m);
        var fees = Q1(Noninterest, 8.135m);
        WithheldBankRevenue Judge() =>
            WithheldBankRevenue.Of(
                [fee, earlier],
                RevenuePriority,
                FeeConcepts,
                [Q1(NetInterest, 31.355m)],
                [fees]
            );

        var withheld = Judge();
        var rows = withheld.Without([fee, earlier]);
        rows.Should().Equal(earlier);
        withheld.Filter([earlier, derived, total], rows).Should().Equal(total);
        fees.EquityIssuerId = Guid.NewGuid();
        Judge().Without([fee]).Should().Equal(fee);
    }

    [Fact]
    public void Confirm_OneComponentRepeatedLater_CitesTheFilingThatStatesBoth()
    {
        var interest = Q1(NetInterest, 31.355m);
        var fees = Q1(Noninterest, 8.135m);
        var later = Q1(NetInterest, 31.355m);
        later.FiledDate = later.FiledDate.AddYears(1);
        later.AccessionNumber = AnnualFiling;
        var selected = BankTopLine.PickForPeriod(null, later, fees);
        FinancialFact Confirm() =>
            FiledBankRevenue.Confirm(selected, [later, interest, fees], NetInterest, Noninterest);

        Confirm().AccessionNumber.Should().Be(Q1Filing);
        Confirm().Value.Should().Be(39_490_000);
        later.Value += 202_000m;
        Confirm().Should().BeNull();
        later.Value -= 202_000m;
        fees.EquityIssuerId = Guid.NewGuid();
        Confirm().Should().BeNull();
    }

    [Fact]
    public void Confirm_OnlyAnEarningsReleaseStatesThePeriod_KeepsItsSum()
    {
        var interest = Q1(NetInterest, 31.355m);
        var fees = Q1(Noninterest, 8.135m);
        interest.Form = fees.Form = DocumentType.EightK;
        var selected = BankTopLine.PickForPeriod(null, interest, fees);

        var confirmed = FiledBankRevenue.Confirm(
            selected,
            [interest, fees],
            NetInterest,
            Noninterest
        );

        confirmed.Value.Should().Be(39_490_000);
        confirmed.Form.Should().Be(DocumentType.EightK);
    }

    // Wilson Bank tags only card fees in 2021 and a total before interest expense for 2022 on.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_TheYearsOnlyLineIsAFee_TakesTheSumUnlessTheYearHasATotalOfItsOwn(
        bool totalsItsYear
    )
    {
        var fee = Q1(ContractRevenue, 1.794m);
        var later = Q1(Revenues, 72.160m);
        later.PeriodStart = later.PeriodStart.AddYears(1);
        later.PeriodEnd = later.PeriodEnd.AddYears(1);
        later.FiscalYear++;
        List<FinancialFact> revenue = [fee, later];
        if (totalsItsYear)
        {
            var year = Q1(Revenues, 184.821m);
            year.PeriodEnd = year.PeriodStart.AddYears(1).AddDays(-1);
            year.FiscalPeriod = SecFiscalPeriod.FullYear;
            year.Form = DocumentType.TenK;
            revenue.Add(year);
        }
        var bank = new BankTopLineFacts.Components(
            [Q1(NetInterest, 31.355m)],
            [Q1(Noninterest, 8.135m)],
            []
        );

        var (facts, _, _) = bank.Read(revenue, RevenuePriority, FeeConcepts, RevenueTotals.None);

        facts.Should().NotContain(fee).And.Contain(later);
        var quarter = facts.Where(f => f.PeriodEnd == fee.PeriodEnd).Select(f => f.Value);
        if (totalsItsYear)
            quarter.Should().BeEmpty();
        else
            quarter.Should().Equal(39_490_000m);
    }

    [Fact]
    public void WithoutContradicted_RestatedPeriod_KeepsTheFirstFiledSumUntilTheNewestIsContradicted()
    {
        var first = (Net: Q1(NetInterest, 31.355m), Fees: Q1(Noninterest, 9.218m));
        var restated = (Net: Q1(NetInterest, 31.355m), Fees: Q1(Noninterest, 8.135m));
        foreach (var fact in new[] { restated.Net, restated.Fees })
        {
            fact.AccessionNumber = Q2Filing;
            fact.FiledDate = fact.FiledDate.AddMonths(3);
        }
        var line = Q1(ContractRevenue, 1.794m);
        var facts = new List<FinancialFact>
        {
            line,
            BankTopLine.PickForPeriod(null, first.Net, first.Fees),
            BankTopLine.PickForPeriod(null, restated.Net, restated.Fees),
        };
        var bank = new BankTopLineFacts.Components(
            [first.Net, restated.Net],
            [first.Fees, restated.Fees],
            []
        );

        List<FinancialFact> Kept() =>
            bank.WithoutContradicted(facts, WithheldBankRevenue.None).Facts;
        Kept().Should().Equal(facts);

        var later = Q1(NetInterest, 32m);
        later.AccessionNumber = AnnualFiling;
        later.FiledDate = restated.Net.FiledDate.AddYears(1);
        bank.NetInterestIncome.Add(later);
        Kept().Should().Equal(line);
    }

    // One figure rounded more coarsely is the same figure, and so are two alike in rounding a unit apart.
    [Theory]
    [InlineData(172_752_000, 173_000_000, true)]
    [InlineData(11_416_000, 11_415_000, true)]
    [InlineData(31_355_000, 32_000_000, false)]
    [InlineData(25_093_000, 24_891_000, false)]
    [InlineData(14_806_000, 14_804_000, false)]
    [InlineData(400_000, 0, false)]
    public void Confirm_ALaterReportRepeatsOneComponent_AllowsRoundingAlone(
        int stated,
        int repeated,
        bool confirms
    )
    {
        var interest = Q1(NetInterest, stated / 1_000_000m);
        var fees = Q1(Noninterest, 55.116m);
        var later = Q1(NetInterest, repeated / 1_000_000m);
        later.FiledDate = later.FiledDate.AddYears(1);
        later.AccessionNumber = AnnualFiling;

        var confirmed = FiledBankRevenue.Confirm(
            BankTopLine.PickForPeriod(null, later, fees),
            [later, interest, fees],
            NetInterest,
            Noninterest
        );

        (confirmed?.Value).Should().Be(confirms ? stated + 55_116_000m : null);
    }

    // Zions' second quarter of 2011: its own 10-Q starts it on March 31 and the next year's on April 1, both with
    // 416.172 + 128.349, and a later 10-K restates the April figure of one part. The older dating is the same quarter,
    // so it cannot bring the figure back. A span that starts a week off, or belongs to another year, is not.
    [Theory]
    [InlineData(-1, 0, false)]
    [InlineData(1, 0, false)]
    [InlineData(-7, 0, true)]
    [InlineData(-1, -1, true)]
    public void WithoutContradicted_TheSameQuarterDatedADayOff_SharesTheContradiction(
        int days,
        int years,
        bool stays
    )
    {
        FinancialFact Dated(FinancialFact fact)
        {
            fact.PeriodStart = fact.PeriodStart.AddDays(days).AddYears(years);
            fact.PeriodEnd = fact.PeriodEnd.AddYears(years);
            fact.FiscalYear += years;
            fact.FiledDate = fact.FiledDate.AddYears(-1);
            fact.AccessionNumber = Q1Filing;
            return fact;
        }
        var restated = Q2(NetInterest, 411.940m);
        restated.FiledDate = restated.FiledDate.AddYears(1);
        restated.AccessionNumber = AnnualFiling;
        var bank = new BankTopLineFacts.Components(
            [Q2(NetInterest, 416.172m), Dated(Q2(NetInterest, 416.172m)), restated],
            [Q2(Noninterest, 128.349m), Dated(Q2(Noninterest, 128.349m))],
            []
        );
        var (sums, _) = bank.Fold([], RevenuePriority, RevenueTotals.None);
        sums.Should().HaveCount(2);

        bank.WithoutContradicted(sums, WithheldBankRevenue.None)
            .Facts.Select(f => f.AccessionNumber)
            .Should()
            .Equal(stays ? [Q1Filing] : []);
    }

    // A worked-out figure for a quarter the filings contradict is the displaced one again.
    [Fact]
    public void Confirm_AWorkedOutSum_FallsOnlyWithTheFiguresFiledForItsPeriod()
    {
        var restated = Q2(NetInterest, 411.940m);
        restated.FiledDate = restated.FiledDate.AddYears(1);
        restated.AccessionNumber = AnnualFiling;
        List<FinancialFact> facts = [Q2(NetInterest, 416.172m), Q2(Noninterest, 128.349m)];
        var workedOut = Q2(BankTopLine.ConceptId, 544.521m);
        workedOut.Form = null;
        workedOut.AccessionNumber = null;
        FinancialFact Confirm() =>
            FiledBankRevenue.Confirm(workedOut, facts, NetInterest, Noninterest);

        Confirm().Should().BeSameAs(workedOut);
        facts.Add(restated);
        Confirm().Should().BeNull();
        facts.RemoveAt(1);
        Confirm().Should().BeSameAs(workedOut);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void WithheldFee_ALaterReportRepeatsOnlyTheFee_StaysWithheld(int days)
    {
        var fee = Q1(ContractRevenue, 1.794m);
        var repeated = Q1(ContractRevenue, 1.794m);
        repeated.PeriodStart = repeated.PeriodStart.AddDays(days);
        repeated.FiledDate = repeated.FiledDate.AddYears(1);
        repeated.AccessionNumber = AnnualFiling;

        WithheldBankRevenue
            .Of(
                [fee, repeated],
                RevenuePriority,
                FeeConcepts,
                [Q1(NetInterest, 31.355m)],
                [Q1(Noninterest, 8.135m)]
            )
            .Without([fee, repeated])
            .Should()
            .BeEmpty();
    }

    // The years shown as a fee take their sums together. Where the filings do not prove one of them, the other takes none
    // either, but its own report still puts its fee inside noninterest income, so it shows no fee as revenue.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_YearsShownAsAFee_TakeTheirSumsOnlyWhereEveryOneIsProven(bool provesBoth)
    {
        FinancialFact Before(FinancialFact fact)
        {
            fact.PeriodStart = fact.PeriodStart.AddYears(-1);
            fact.PeriodEnd = fact.PeriodEnd.AddYears(-1);
            fact.FiscalYear--;
            fact.FiledDate = fact.FiledDate.AddYears(-1);
            fact.AccessionNumber = Q1Filing;
            return fact;
        }
        var bank = new BankTopLineFacts.Components(
            [Year(NetInterest, 906.681m), Before(Year(NetInterest, 796.287m))],
            [Year(Noninterest, 282.568m), Before(Year(Noninterest, provesBoth ? 259.478m : 100m))],
            []
        );
        // The newest total equals its sum, so the fold leaves the years before it as tagged.
        bank.NetInterestIncome.Add(Q1(NetInterest, 394.248m));
        bank.NoninterestIncome.Add(Q1(Noninterest, 104.035m));

        var (facts, priority, _) = bank.Read(
            [
                Q1(Revenues, 498.283m),
                Year(ContractRevenue, 200.673m),
                Before(Year(ContractRevenue, 185.945m)),
            ],
            RevenuePriority,
            FeeConcepts,
            RevenueTotals.None
        );

        FlowFactRows
            .Pick(facts, priority, false, null, yearsFromReports: false)
            .Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear)
            .OrderBy(f => f.FiscalYear)
            .Select(f => f.Value)
            .Should()
            .Equal(provesBoth ? [1_055_765_000m, 1_189_249_000m] : [185_945_000m]);
    }

    [Fact]
    public void Confirm_LaterNonPeriodicReport_UsesThePeriodicComponentsBeforeDate()
    {
        var interest = Q1(NetInterest, 31.355m);
        var fees = Q1(Noninterest, 8.135m);
        var selected = BankTopLine.PickForPeriod(null, interest, fees);
        var other = new[] { Q1(NetInterest, 31.355m), Q1(Noninterest, 9.218m) };
        foreach (var fact in other)
        {
            fact.AccessionNumber = Q2Filing;
            fact.Form = DocumentType.EightK;
            fact.FiledDate = fact.FiledDate.AddDays(1);
        }
        FinancialFact Confirm() =>
            FiledBankRevenue.Confirm(
                selected,
                [.. other, interest, fees],
                NetInterest,
                Noninterest
            );

        Confirm().AccessionNumber.Should().Be(Q1Filing);
        foreach (var fact in other)
            fact.Form = DocumentType.TenQ;
        Confirm().Value.Should().Be(40_573_000);
        Confirm().AccessionNumber.Should().Be(Q2Filing);
        other[0].Value -= other[1].Value - fees.Value;
        other[0].AccessionNumber = AnnualFiling;
        Confirm().Should().BeNull();
    }

    [Fact]
    public void Fold_RevenuesIsAFeeSlice_EveryPeriodReadsTheBankSum()
    {
        var picked = PickMillions(
            [Q1(Revenues, 172m), Q2(Revenues, 182m), Year(Revenues, 662m)],
            [Q1(NetInterest, 662m), Q2(NetInterest, 677m), Year(NetInterest, 2_627m)],
            [Q1(Noninterest, 187m), Q2(Noninterest, 460m), Year(Noninterest, 758m)]
        );

        picked
            .Should()
            .BeEquivalentTo(
                new Dictionary<SecFiscalPeriod, decimal>
                {
                    [SecFiscalPeriod.Q1] = 849m,
                    [SecFiscalPeriod.Q2] = 1_137m,
                    [SecFiscalPeriod.FullYear] = 3_385m,
                }
            );
    }

    // The sum declares the coarser of its parts' precisions, and none where a part declares none.
    [Theory]
    [InlineData(-6, -3, -6)]
    [InlineData(-3, -5, -5)]
    [InlineData(null, -3, null)]
    [InlineData(-3, null, null)]
    public void Fold_TheBankSum_IsAsRoundAsItsCoarserPart(int? interest, int? other, int? sum)
    {
        var (first, second) = (Q1(NetInterest, 662m), Q1(Noninterest, 187m));
        (first.Decimals, second.Decimals) = (interest, other);

        var (facts, _) = BankTopLine.Fold([], [first], [second], RevenuePriority);

        facts
            .Single(fact => fact.FinancialConceptId == BankTopLine.ConceptId)
            .Decimals.Should()
            .Be(sum);
    }

    // A filer with no bank lines still passes the fold, which drops the year its own filing shows is
    // a slice of the top line (RevenueSlices): the year reads the tag stating the whole.
    [Fact]
    public void Fold_RevenueYearItsFilingShowsIsASlice_YearReadsTheWholeLine()
    {
        var nineMonths = Fact(
            ContractRevenue,
            14_730m,
            Q2Filing,
            SecFiscalPeriod.Q3,
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 9, 30),
            new DateOnly(2025, 11, 6)
        );

        var (facts, priority) = BankTopLine.Fold(
            [Year(Revenues, 12_794m), Year(ContractRevenue, 20_407m), nineMonths],
            [],
            [],
            RevenuePriority
        );

        FinancialFactSeriesShaper
            .PickBestFact(facts.Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear), priority)
            .Value.Should()
            .Be(20_407_000_000m);
    }

    [Fact]
    public void Fold_RevenuesEqualsTheSum_KeepsTheFilersOwnFacts()
    {
        var (facts, _) = BankTopLine.Fold(
            [Q1(Revenues, 849m), Q2(Revenues, 1_137m)],
            [Q1(NetInterest, 662m), Q2(NetInterest, 677m)],
            [Q1(Noninterest, 187m), Q2(Noninterest, 460m)],
            RevenuePriority
        );

        facts.Should().OnlyContain(fact => fact.FinancialConceptId == Revenues);
    }

    [Fact]
    public void Fold_RevenuesIsABroaderLine_KeepsRevenues()
    {
        // Revenue before interest expense sits well above net interest plus noninterest income.
        var picked = PickMillions(
            [Q1(Revenues, 1_150m), Q2(Revenues, 1_480m)],
            [Q1(NetInterest, 662m), Q2(NetInterest, 677m)],
            [Q1(Noninterest, 187m), Q2(Noninterest, 460m)]
        );

        picked[SecFiscalPeriod.Q1].Should().Be(1_150m);
        picked[SecFiscalPeriod.Q2].Should().Be(1_480m);
    }

    [Fact]
    public void Fold_RevenueBeforeInterestExpenseNearsTheSumWhenRatesAreLow_KeepsRevenues()
    {
        // Raymond James tags revenue before interest expense. Its newest quarter here is the one
        // ended 2020-12-31 (2,260 against 165 + 2,057, 1.7% above); the year is its fiscal 2023
        // (12,992 against 2,375 + 9,244), which proves the line a broader one.
        var picked = PickMillions(
            [Q2(Revenues, 2_260m), Year(Revenues, 12_992m)],
            [Q2(NetInterest, 165m), Year(NetInterest, 2_375m)],
            [Q2(Noninterest, 2_057m), Year(Noninterest, 9_244m)]
        );

        picked[SecFiscalPeriod.Q2].Should().Be(2_260m);
        picked[SecFiscalPeriod.FullYear].Should().Be(12_992m);
    }

    [Fact]
    public void Fold_OnePeriodAboveTheSumByItsInterestExpense_KeepsRevenues()
    {
        // A comparison loads one period: Raymond James's quarter ended 2020-12-31 alone, 1.7%
        // above 165 + 2,057 by exactly its 38 of interest expense.
        var interestExpense = Guid.NewGuid();
        var (facts, priority) = BankTopLine.Fold(
            [Q2(Revenues, 2_260m)],
            [Q2(NetInterest, 165m)],
            [Q2(Noninterest, 2_057m)],
            RevenuePriority,
            [Q2(interestExpense, 38m)]
        );

        FinancialFactSeriesShaper.PickBestFact(facts, priority).Value.Should().Be(2_260_000_000m);
    }

    [Fact]
    public void Fold_RevenuesIsTheTaxableEquivalentTotal_EveryPeriodReadsTheBankSum()
    {
        // US Bancorp tags its taxable-equivalent total net revenue as Revenues, about half a
        // percent above the GAAP components beside it (FY2025: 28,656 against 16,649 + 11,891).
        var picked = PickMillions(
            [Q1(Revenues, 7_288m), Q2(Revenues, 7_712m), Year(Revenues, 28_656m)],
            [Q1(NetInterest, 4_263m), Q2(NetInterest, 4_361m), Year(NetInterest, 16_649m)],
            [Q1(Noninterest, 2_997m), Q2(Noninterest, 3_325m), Year(Noninterest, 11_891m)]
        );

        picked
            .Should()
            .BeEquivalentTo(
                new Dictionary<SecFiscalPeriod, decimal>
                {
                    [SecFiscalPeriod.Q1] = 7_260m,
                    [SecFiscalPeriod.Q2] = 7_686m,
                    [SecFiscalPeriod.FullYear] = 28_540m,
                }
            );
    }

    [Fact]
    public void Fold_RevenuesLeavesALineOutOfTheSum_EveryPeriodReadsTheBankSum()
    {
        // A total stated after the credit-loss provision sits a few percent under the sum.
        var picked = PickMillions(
            [Q1(Revenues, 840m), Q2(Revenues, 1_100m)],
            [Q1(NetInterest, 662m), Q2(NetInterest, 677m)],
            [Q1(Noninterest, 187m), Q2(Noninterest, 460m)]
        );

        picked[SecFiscalPeriod.Q1].Should().Be(849m);
        picked[SecFiscalPeriod.Q2].Should().Be(1_137m);
    }

    [Fact]
    public void Fold_NewestPeriodLacksAComponent_KeepsRevenuesEverywhere()
    {
        // Without a newest-period sum to prove the line partial, no history splices onto it.
        var picked = PickMillions(
            [Q1(Revenues, 172m), Q2(Revenues, 182m)],
            [Q1(NetInterest, 662m), Q2(NetInterest, 677m)],
            [Q1(Noninterest, 187m)]
        );

        picked[SecFiscalPeriod.Q1].Should().Be(172m);
        picked[SecFiscalPeriod.Q2].Should().Be(182m);
    }

    [Fact]
    public void Fold_NoRevenueTag_FillsFromTheBankSum()
    {
        var picked = PickMillions(
            [],
            [Q1(NetInterest, 662m), Q2(NetInterest, 677m)],
            [Q1(Noninterest, 187m), Q2(Noninterest, 460m)]
        );

        picked[SecFiscalPeriod.Q1].Should().Be(849m);
        picked[SecFiscalPeriod.Q2].Should().Be(1_137m);
    }

    [Fact]
    public void Fold_HeadlineYear_IsNeverFilledFromTheSum()
    {
        // A year that reports its own broader line keeps one measure, so a quarter it leaves
        // untagged stays empty rather than reading the other measure.
        var picked = PickMillions(
            [Q2(Revenues, 1_480m)],
            [Q1(NetInterest, 662m), Q2(NetInterest, 677m)],
            [Q1(Noninterest, 187m), Q2(Noninterest, 460m)]
        );

        picked.Should().NotContainKey(SecFiscalPeriod.Q1);
        picked[SecFiscalPeriod.Q2].Should().Be(1_480m);
    }

    [Fact]
    public void Fold_YearWithoutRevenue_FillsFromTheSum()
    {
        var (facts, priority) = BankTopLine.Fold(
            [Year(Revenues, 4_400m)],
            [Year(NetInterest, 2_627m), Q1(NetInterest, 662m)],
            [Year(Noninterest, 758m), Q1(Noninterest, 187m)],
            RevenuePriority
        );

        facts
            .Select(f => (f.FiscalYear, f.Value / 1_000_000m))
            .Should()
            .BeEquivalentTo(new[] { (2025, 4_400m), (2026, 849m) });
    }

    [Fact]
    public void Fold_PartialRevenues_LeavesNoRevenueFactInAYearTheSumReaches()
    {
        // Zions' FY2025 10-K tags no fourth quarter for Revenues; a fourth quarter derived as the
        // year less its first three quarters must read one measure throughout.
        var (facts, _) = BankTopLine.Fold(
            [Year(Revenues, 662m), Q1(Revenues, 172m)],
            [Year(NetInterest, 2_627m), Q1(NetInterest, 662m)],
            [Year(Noninterest, 758m), Q1(Noninterest, 187m)],
            RevenuePriority
        );

        facts.Should().OnlyContain(f => f.FinancialConceptId == BankTopLine.ConceptId);
    }

    [Fact]
    public void Fold_ContractTagIsTheNewestSlice_TheHeadlineDecides()
    {
        // A fee-only contract tag beside the broader Revenues line is never the line being tested.
        var picked = PickMillions(
            [Q2(Revenues, 1_480m), Q2(ContractRevenue, 182m)],
            [Q2(NetInterest, 677m)],
            [Q2(Noninterest, 460m)]
        );

        picked[SecFiscalPeriod.Q2].Should().Be(1_480m);
    }

    [Fact]
    public void Fold_ComponentsFromDifferentFilings_DoNotPair()
    {
        // Each sum is one filing's two components for one period.
        var restatedNoninterest = Q1(Noninterest, 187m);
        restatedNoninterest.AccessionNumber = Q2Filing;

        var picked = PickMillions(
            [Q1(Revenues, 172m)],
            [Q1(NetInterest, 662m)],
            [restatedNoninterest]
        );

        picked[SecFiscalPeriod.Q1].Should().Be(172m);
    }

    [Fact]
    public void Fold_SummedFact_CarriesTheBankConceptAndTheFiling()
    {
        var (facts, _) = BankTopLine.Fold(
            [Q2(Revenues, 182m)],
            [Q2(NetInterest, 677m)],
            [Q2(Noninterest, 460m)],
            RevenuePriority
        );

        var sum = facts.Single(f => f.FinancialConceptId == BankTopLine.ConceptId);
        sum.AccessionNumber.Should().Be(Q2Filing);
        sum.Form.Should().Be(DocumentType.TenQ);
        sum.FiledDate.Should().Be(new DateOnly(2026, 8, 6));
        sum.PeriodStart.Should().Be(new DateOnly(2026, 4, 1));
        sum.PeriodEnd.Should().Be(new DateOnly(2026, 6, 30));
    }

    [Fact]
    public void Fold_NonPositiveSum_IsNoTopLine()
    {
        var picked = PickMillions([], [Q2(NetInterest, -40m)], [Q2(Noninterest, 10m)]);

        picked.Should().BeEmpty();
    }
}
