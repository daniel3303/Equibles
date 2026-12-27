using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A filing that states a part of revenue under the alias's first tag beside the total under a later
/// one. Figures are the filers' own unless a test says otherwise, each filing's facts for one period.
/// </summary>
public class RevenueTotalProofTests
{
    private const string Revenues = "Revenues";
    private const string Contract = "RevenueFromContractWithCustomerExcludingAssessedTax";
    private const string ContractWithTax = "RevenueFromContractWithCustomerIncludingAssessedTax";
    private const string SalesNet = "SalesRevenueNet";
    private const string NetOfInterest = "RevenuesNetOfInterestExpense";
    private const string GrossProfit = "GrossProfit";
    private const string Cost = "CostOfGoodsAndServicesSold";
    private const string CostOfRevenue = "CostOfRevenue";
    private const string CostOfGoods = "CostOfGoodsSold";
    private const string CostBeforeDepreciation =
        "CostOfGoodsAndServiceExcludingDepreciationDepletionAndAmortization";
    private const string CostsAndExpenses = "CostsAndExpenses";
    private const string OperatingExpenses = "OperatingExpenses";
    private const string OperatingIncome = "OperatingIncomeLoss";
    private const string Nonoperating = "NonoperatingIncomeExpense";
    private const string Pretax =
        "IncomeLossFromContinuingOperationsBeforeIncomeTaxesExtraordinaryItemsNoncontrollingInterest";

    private static readonly Guid Issuer = Guid.NewGuid();

    private static readonly Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> ConceptsById =
        RevenueTotalProof
            .RevenueConcepts.Select(c => (c.Taxonomy, c.Tag))
            .Concat(RevenueTotalProof.EvidencePairs)
            .Distinct()
            .ToDictionary(_ => Guid.NewGuid());

    private static readonly Dictionary<Guid, int> RevenuePriority = RevenueTotalProof
        .RevenueConcepts.Select((c, rank) => (Id: Id(c.Tag, c.Taxonomy), Rank: rank))
        .ToDictionary(c => c.Id, c => c.Rank);

    [Theory]
    [InlineData("ProductOrServiceAxis=ServiceMember", 23_161, true)]
    [InlineData("ProductOrServiceAxis=ProductMember", 23_161, false)]
    [InlineData("RegionAxis=ServiceMember", 23_161, false)]
    [InlineData("RegionAxis=West=ServiceMember", 23_161, false)]
    [InlineData("ProductOrServiceAxis=ServiceMember", 23_160, false)]
    public void ShowsBreakdown_OnlyDistinctMembersOfOneCompleteAxisProveThePart(
        string context,
        int services,
        bool proven
    )
    {
        var claim = ClaimFor(
            "0001007587-20-000011",
            new(2019, 1, 1),
            new(2019, 3, 31),
            13_215_000,
            36_376_000
        );
        var statement = Statement(
            claim.Filing.End,
            "3 Months Ended",
            1_000,
            (Contract, 36_376, false),
            (Contract, 13_215, false),
            (Contract, services, false)
        );
        statement.Rows[1].PresentationContext = "ProductOrServiceAxis=ProductMember";
        statement.Rows[2].PresentationContext = context;
        bool Shows() =>
            RevenueTotalProof.ShowsBreakdown(statement, claim, ConceptsById[claim.TotalConceptId]);

        Shows().Should().Be(proven);
        statement.Columns[0].Scale = 1;
        Shows().Should().BeFalse();
        statement.Columns[0].Scale = 1_000;
        statement.Columns[0].Currency = "CAD";
        Shows().Should().BeFalse();
    }

    [Fact]
    public void ForSelection_PromotedQuarter_MatchesItsSourceAndPreservesTheNewStamp()
    {
        var (claim, facts) = Claimed(
            "0001007587-20-000011",
            new(2019, 10, 1),
            new(2019, 12, 31),
            30,
            100
        );
        var totals = new FiledRevenueTotals(new([claim], new HashSet<RevenueFigure>()), facts);
        var selected = facts[0].Restamped(2019, SecFiscalPeriod.Q4);
        var result = totals.ForSelection(selected);

        result.FiscalPeriod.Should().Be(SecFiscalPeriod.Q4);
        result.FinancialConceptId.Should().Be(claim.TotalConceptId);
        result.Value.Should().Be(100);
        result.AccessionNumber.Should().Be(selected.AccessionNumber);
        selected.Value++;
        totals.ForSelection(selected).Should().BeSameAs(selected);
        selected.Value--;
        selected.EquityIssuerId = Guid.NewGuid();
        totals.ForSelection(selected).Should().BeSameAs(selected);
    }

    private const string AmendedQuarter = "0001493152-23-040518";
    private const string UnchangedAmendment = "0001493152-24-014651";

    [Theory]
    [InlineData(7_988, 7_988, true)]
    [InlineData(7_987, 7_987, false)]
    [InlineData(7_988, 7_841, false)]
    // Filed for several registrants, neither the repeated amount nor the sums of the prior report count
    // without the issuer's own statement.
    [InlineData(7_988, 7_988, false, UnchangedAmendment)]
    [InlineData(7_988, 7_988, true, UnchangedAmendment, true)]
    [InlineData(7_988, 7_988, false, AmendedQuarter)]
    [InlineData(7_988, 7_988, true, AmendedQuarter, true)]
    public void Weigh_AmendmentWithoutCosts_OnlyAnUnchangedCorroboratedQuarterCompares(
        int amount,
        int other,
        bool comparable,
        string sharedFiling = null,
        bool ownStatement = false
    )
    {
        var (claim, annual) = Claimed(
            "0001493152-24-014652",
            new(2022, 1, 1),
            new(2022, 12, 31),
            34_741,
            36_025
        );
        var original = Filing(
            AmendedQuarter,
            new(2022, 7, 1),
            new(2022, 9, 30),
            (Revenues, 7_988),
            (GrossProfit, 7_005),
            (CostOfRevenue, 983)
        );
        var amendment = Filing(
            UnchangedAmendment,
            new(2022, 7, 1),
            new(2022, 9, 30),
            (Revenues, amount),
            (Contract, other)
        );
        foreach (var fact in amendment)
            fact.Form = DocumentType.TenQa;
        var totals = new RevenueTotals([claim]);
        var revenue = RevenueOf([.. annual, .. original, .. amendment]);
        var verdict = RevenueTotalProof
            .Weigh(
                totals,
                RevenueTotalProof.Readings(totals, revenue, forComparison: true),
                revenue,
                EvidenceOf(original),
                ConceptsById,
                ownStatement
                    ? StatementsOf(
                        (
                            sharedFiling,
                            Statement(
                                new(2022, 9, 30),
                                "3 Months Ended",
                                1,
                                (Revenues, 7_988, false)
                            )
                        )
                    )
                    : StatementsOf(),
                sharedFiling == null
                    ? null
                    : new HashSet<(Guid, string)> { (Issuer, sharedFiling) },
                confirmUnchangedAmendments: true
            )
            .AsOriginallyReported();

        verdict.Comparable(annual[1], amendment[0]).Should().Be(comparable);
    }

    // Andersons 2015: "Revenues" holds a side line, and gross profit plus cost is the sales figure.
    [Fact]
    public void Settle_GrossProfitTiesToALargerFigure_RaisesThePart()
    {
        var facts = Year(
            "0000821026-16-000068",
            2015,
            (Revenues, 5_447_000),
            (SalesNet, 4_198_495_000),
            (GrossProfit, 375_838_000),
            (Cost, 3_822_657_000),
            (OperatingExpenses, 338_114_000)
        );

        Shown(facts).Should().Be(4_198_495_000);
    }

    // NetApp fiscal 2026: the gross profit and the two steps to operating income name one figure.
    [Fact]
    public void Settle_OperatingIncomeAndGrossProfitAgree_RaisesThePart()
    {
        var facts = Filing(
            "0001193125-26-259683",
            new(2025, 4, 26),
            new(2026, 4, 24),
            (Revenues, 6_237_000_000),
            (Contract, 6_925_000_000),
            (GrossProfit, 4_899_000_000),
            (Cost, 2_026_000_000),
            (OperatingExpenses, 3_225_000_000),
            (OperatingIncome, 1_674_000_000),
            (Nonoperating, -26_000_000),
            (Pretax, 1_648_000_000)
        );

        Shown(facts).Should().Be(6_925_000_000);
        Settle(facts)
            .Claims.Single()
            .Identities.Should()
            .Be(
                RevenueIdentities.GrossProfit | RevenueIdentities.CostOfRevenueAndOperatingExpenses
            );
    }

    // Alliance fiscal 2026 states no gross profit: cost, then operating expenses, leave its income.
    [Fact]
    public void Settle_TwoStepsAlone_RaisesThePart()
    {
        var facts = Filing(
            "0001493152-26-042141",
            new(2025, 7, 1),
            new(2026, 6, 30),
            (Revenues, 2_700_000),
            (Contract, 1_148_986_000),
            (CostBeforeDepreciation, 996_662_000),
            (OperatingExpenses, 125_105_000),
            (OperatingIncome, 27_219_000),
            (Nonoperating, -8_405_000),
            (Pretax, 18_814_000)
        );

        Shown(facts).Should().Be(1_148_986_000);
    }

    // Verra 2025: operating income and pretax income each lead back to the contract revenue.
    [Fact]
    public void Settle_CostsAndExpensesAgreeWithPretaxIncome_RaisesThePart()
    {
        var facts = Year(
            "0001193125-26-067293",
            2025,
            (Revenues, 132_969_000),
            (Contract, 979_079_000),
            (CostsAndExpenses, 740_665_000),
            (OperatingIncome, 238_414_000),
            (Nonoperating, -43_432_000),
            (Pretax, 194_982_000)
        );

        Shown(facts).Should().Be(979_079_000);
    }

    // Xponential 2025: only operating income ties, so the filing's own statement has to agree.
    [Fact]
    public void Settle_OperatingIncomeAlone_NeedsTheStatement()
    {
        var facts = Xponential();

        Shown(facts).Should().Be(11_092_000);
        Shown(facts, Statement(2025, (Contract, 314_879, false))).Should().Be(314_879_000);
    }

    // Blue Owl, first quarter of 2024: it states no operating income, only the pretax identity ties.
    [Fact]
    public void Settle_PretaxIncomeAlone_NeedsTheStatement()
    {
        DateOnly start = new(2024, 1, 1);
        DateOnly end = new(2024, 3, 31);
        var facts = Filing(
            "0001823945-24-000041",
            start,
            end,
            (Revenues, 120_161_000),
            (Contract, 513_340_000),
            (CostsAndExpenses, 357_734_000),
            (Nonoperating, -28_822_000),
            (Pretax, 126_784_000)
        );

        Shown(facts).Should().Be(120_161_000);
        Shown(facts, Statement(end, "3 Months Ended", 1_000, (Contract, 513_340, false)))
            .Should()
            .Be(513_340_000);
    }

    // Keros 2025 states no cost but its operating expenses; a tie this loose needs the statement.
    [Fact]
    public void Settle_OperatingExpensesAlone_NeedsTheStatement()
    {
        var facts = Keros();

        Shown(facts).Should().Be(243_864_000);
        Shown(facts, Statement(2025, (Contract, 244_061, false))).Should().Be(244_061_000);
    }

    // The same filing with a cost of revenue: its operating expenses are no longer all its costs.
    [Fact]
    public void Settle_OperatingExpensesBesideACostOfRevenue_ProveNothing()
    {
        List<FinancialFact> facts =
        [
            .. Keros(),
            .. Year("0001664710-26-000018", 2025, (CostOfRevenue, 1_000_000)),
        ];

        Shown(facts, Statement(2025, (Contract, 244_061, false))).Should().Be(243_864_000);
    }

    // Williams 2025: its smaller total is right, contract revenue being stated before derivatives.
    [Fact]
    public void Settle_TheFirstTagIsTheProvenTotal_KeepsIt()
    {
        var facts = Year(
            "0000107263-26-000006",
            2025,
            (Revenues, 11_950_000_000),
            (Contract, 14_899_000_000),
            (CostsAndExpenses, 7_754_000_000),
            (OperatingIncome, 4_196_000_000),
            (Pretax, 3_625_000_000)
        );

        Shown(facts).Should().Be(11_950_000_000);
    }

    // Dollar Tree fiscal 2025: gross profit is on net sales, and other revenue comes on top.
    [Fact]
    public void Settle_GrossProfitAloneTiesToASmallerFigure_KeepsTheLarger()
    {
        var facts = Filing(
            "0000935703-26-000025",
            new(2025, 2, 2),
            new(2026, 1, 31),
            (Revenues, 19_411_800_000),
            (Contract, 19_395_700_000),
            (GrossProfit, 7_050_700_000),
            (Cost, 12_345_000_000),
            (OperatingIncome, 1_653_100_000),
            (Pretax, 1_629_500_000)
        );

        Shown(facts).Should().Be(19_411_800_000);
    }

    // Rocky Mountain Chocolate fiscal 2015: a cost of sales ties to sales, all costs to revenues.
    // Shell Midstream, second quarter of 2021: operating and pretax income each name another figure.
    [Fact]
    public void Settle_TwoFiguresTie_KeepsTheFirstTag()
    {
        var partialCosts = Filing(
            "0001437749-15-011158",
            new(2014, 3, 1),
            new(2015, 2, 28),
            (Revenues, 41_508_376),
            (SalesNet, 32_100_824),
            (GrossProfit, 11_884_991),
            (CostOfRevenue, 20_215_833),
            (CostsAndExpenses, 35_543_409),
            (OperatingIncome, 5_964_967)
        );
        var conflicting = Filing(
            "0001610466-21-000027",
            new(2021, 4, 1),
            new(2021, 6, 30),
            (Revenues, 148_000_000),
            (Contract, 134_000_000),
            (CostsAndExpenses, 83_000_000),
            (OperatingIncome, 65_000_000),
            (Nonoperating, 115_000_000),
            (Pretax, 166_000_000)
        );

        Shown(partialCosts).Should().Be(41_508_376);
        Shown(conflicting).Should().Be(148_000_000);
    }

    // Labcorp 2015 states two costs, each tying to another revenue figure, so neither is an operand.
    // MKS, first quarter of 2018: three cost figures, beside contract revenue a thousand times too high.
    [Fact]
    public void Settle_ACostStatedTwice_ProvesNothing()
    {
        var facts = Year(
            "0000920148-16-000162",
            2015,
            (SalesNet, 8_505_700_000),
            (Revenues, 8_680_100_000),
            (GrossProfit, 2_903_300_000),
            (CostOfRevenue, 5_776_800_000),
            (Cost, 5_602_400_000),
            (OperatingIncome, 1_002_900_000)
        );
        var scaleError = Filing(
            "0001193125-18-155740",
            new(2018, 1, 1),
            new(2018, 3, 31),
            (Contract, 554_275_000_000),
            (SalesNet, 554_275_000),
            (GrossProfit, 262_855_000),
            ("CostOfGoodsSold", 261_321_000),
            ("CostOfServices", 30_099_000),
            (Cost, 291_420_000),
            (OperatingIncome, 131_639_000)
        );

        Settle(facts).Claims.Should().BeEmpty();
        Settle(scaleError).Claims.Should().BeEmpty();
    }

    // Iridium, first quarter of 2018: contract revenue tagged a thousand times too high gives way.
    [Fact]
    public void Settle_AScaleErrorAboveTheProvenTotal_LowersToTheTotal()
    {
        var facts = Filing(
            "0001418819-18-000010",
            new(2018, 1, 1),
            new(2018, 3, 31),
            (Contract, 89_742_000_000),
            (SalesNet, 119_148_000),
            ("CostOfGoodsSold", 15_214_000),
            (CostsAndExpenses, 99_709_000),
            (OperatingIncome, 19_439_000),
            (Nonoperating, -4_128_000),
            (Pretax, 15_311_000)
        );

        Shown(facts).Should().Be(119_148_000);
    }

    // Round numbers: operating expenses of 80 already hold the cost of 30, so 100 is the revenue and
    // counting the cost again would "prove" 130.
    [Fact]
    public void Settle_OperatingExpensesThatHoldTheCost_DoNotCountItTwice()
    {
        var facts = Year(
            "0000000000-26-000001",
            2025,
            (Contract, 100),
            (Revenues, 90),
            (SalesNet, 130),
            (OperatingExpenses, 80),
            (CostOfRevenue, 30),
            (OperatingIncome, 20)
        );

        Shown(facts).Should().Be(90);
    }

    // Coterra 2024: costs tie to contract revenue only because small lines cancel, and the statement's
    // marked total is the other figure. SM Energy, third quarter of 2025: a rounding tie, the same way.
    [Fact]
    public void Settle_TheStatementStatesAnotherTotal_KeepsTheFirstTag()
    {
        var coterra = Year(
            "0000858470-25-000075",
            2024,
            (Revenues, 5_458_000_000),
            (Contract, 5_461_000_000),
            ("DirectOperatingCosts", 658_000_000),
            (CostsAndExpenses, 4_072_000_000),
            (OperatingIncome, 1_389_000_000),
            (Pretax, 1_345_000_000)
        );
        DateOnly end = new(2025, 9, 30);
        var smEnergy = Filing(
            "0000893538-26-000147",
            new(2025, 7, 1),
            end,
            (Revenues, 812_000_000),
            (ContractWithTax, 811_000_000),
            (CostsAndExpenses, 565_000_000),
            (OperatingIncome, 246_000_000),
            (Pretax, 204_000_000)
        );

        Shown(
                coterra,
                Statement(
                    new(2024, 12, 31),
                    "12 Months Ended",
                    1_000_000,
                    (Contract, 5_461, false),
                    (Revenues, 5_458, true)
                )
            )
            .Should()
            .Be(5_458_000_000);
        Shown(
                smEnergy,
                Statement(
                    end,
                    "3 Months Ended",
                    1_000_000,
                    (ContractWithTax, 811, false),
                    (Revenues, 812, true)
                )
            )
            .Should()
            .Be(812_000_000);
    }

    // The statement refuses even what two identities prove (Verra's figures under another total).
    [Fact]
    public void Settle_TheStatementContradictsTwoIdentities_KeepsTheFirstTag()
    {
        var facts = Year(
            "0001193125-26-067293",
            2025,
            (Revenues, 132_969_000),
            (Contract, 979_079_000),
            (CostsAndExpenses, 740_665_000),
            (OperatingIncome, 238_414_000),
            (Nonoperating, -43_432_000),
            (Pretax, 194_982_000)
        );

        Shown(facts, Statement(2025, (Revenues, 132_969, true), (Contract, 979_079, false)))
            .Should()
            .Be(132_969_000);
    }

    // Lands' End fiscal 2024: its costs and expenses leave out the cost of sales, so they add up to the
    // gross profit, a figure no revenue tag states. The statement's only revenue line settles it.
    [Fact]
    public void Settle_AnIdentityMatchesNoFigure_NeedsTheStatement()
    {
        DateOnly end = new(2025, 1, 31);
        var facts = LandsEnd();

        Shown(facts).Should().Be(1_154_442_000);
        Shown(facts, Statement(end, "12 Months Ended", 1_000, (Contract, 1_362_935, false)))
            .Should()
            .Be(1_362_935_000);
        // The same filing, had its statement marked two totals.
        Shown(
                facts,
                Statement(
                    end,
                    "12 Months Ended",
                    1_000,
                    (Contract, 1_362_935, true),
                    (Revenues, 1_154_442, true)
                )
            )
            .Should()
            .Be(1_154_442_000);
    }

    // Teradata, nine months of 2018: operating and pretax income agree on 737M, a relationship of
    // their own, so the statement cannot settle the gross profit's figure.
    [Fact]
    public void Settle_TwoIdentitiesAgreeOnNoFigure_KeepsTheFirstTag()
    {
        DateOnly end = new(2018, 9, 30);
        var facts = Filing(
            "0000816761-18-000036",
            new(2018, 1, 1),
            end,
            (Revenues, 27_000_000),
            (Contract, 1_576_000_000),
            (GrossProfit, 737_000_000),
            (Cost, 839_000_000),
            (CostsAndExpenses, 717_000_000),
            (OperatingIncome, 20_000_000),
            (Nonoperating, -12_000_000),
            (Pretax, 8_000_000)
        );

        Settle(facts, Statement(end, "9 Months Ended", 1_000_000, (Contract, 1_576, true)))
            .Claims.Should()
            .BeEmpty();
    }

    // Lazard 2024 states revenue before and after interest expense, two totals its costs cannot choose
    // between.
    [Fact]
    public void Settle_RevenueNetOfInterestExpense_NeverReplacesTheGrossFigure()
    {
        var facts = Year(
            "0001311370-26-000008",
            2024,
            (Revenues, 3_139_904_000),
            (NetOfInterest, 3_051_837_000),
            (CostsAndExpenses, 2_665_365_000),
            (OperatingIncome, 386_472_000)
        );

        Shown(facts, Statement(2024, (NetOfInterest, 3_051_837, false))).Should().Be(3_139_904_000);
    }

    // Philip Morris 2022 states revenue with and without excise taxes; the figure without them, the
    // one its gross profit is on, already ranks first.
    [Fact]
    public void Settle_RevenueWithExciseTaxes_IsNotRaised()
    {
        var facts = Year(
            "0001413329-23-000025",
            2022,
            (Contract, 31_762_000_000),
            (ContractWithTax, 80_669_000_000),
            (GrossProfit, 20_360_000_000),
            (Cost, 11_402_000_000),
            (OperatingIncome, 12_246_000_000),
            ("InterestIncomeExpenseNet", -588_000_000),
            (Pretax, 11_634_000_000)
        );

        Shown(facts).Should().Be(31_762_000_000);
    }

    // A filing with both bank components keeps the bank rule even where an identity ties (Verra's
    // figures, with the two components added).
    [Fact]
    public void Settle_AFilingWithBankComponents_LeavesTheBankRule()
    {
        var facts = Year(
            "0001193125-26-067293",
            2025,
            (Revenues, 132_969_000),
            (Contract, 979_079_000),
            (CostsAndExpenses, 740_665_000),
            (OperatingIncome, 238_414_000),
            (Nonoperating, -43_432_000),
            (Pretax, 194_982_000),
            ("InterestIncomeExpenseNet", 677_000_000),
            ("NoninterestIncome", 460_000_000)
        );

        Settle(facts).Claims.Should().BeEmpty();
    }

    // Noah restated 2015 to the thousand. The latest reading and the original one keep the filing each
    // read before, and show the total that filing proves.
    [Fact]
    public void Read_EachReading_KeepsItsFilingAndTakesThatFilingsTotal()
    {
        const string first = "0001193125-17-131403";
        const string restated = "0001193125-18-140948";
        List<FinancialFact> facts =
        [
            .. Year(
                first,
                2015,
                (Revenues, 1_114_710_141),
                (SalesNet, 2_119_927_841),
                (CostsAndExpenses, 1_561_151_893),
                (OperatingIncome, 558_775_948),
                (Nonoperating, 76_058_379),
                (Pretax, 634_834_327)
            ),
            .. Year(
                restated,
                2015,
                (Revenues, 1_114_711_000),
                (SalesNet, 2_119_927_000),
                (CostsAndExpenses, 1_561_151_000),
                (OperatingIncome, 558_776_000),
                (Nonoperating, 76_060_000),
                (Pretax, 634_836_000)
            ),
        ];
        var revenue = RevenueOf(facts);
        var read = Settle(facts).Read(revenue);

        foreach (var original in new[] { false, true })
        {
            var before = Pick(revenue, original);
            var after = Pick(read, original);

            before.AccessionNumber.Should().Be(original ? first : restated);
            after.AccessionNumber.Should().Be(before.AccessionNumber);
            after.Value.Should().Be(original ? 2_119_927_841 : 2_119_927_000);
            after.FinancialConceptId.Should().Be(Id(SalesNet));
        }
    }

    // Only the later annual report proves the year: the first one's part gives way to its total, and the
    // original reading, which judges the first filing alone, keeps it.
    [Fact]
    public void Read_OnlyALaterReportProvesTheYear_ShowsItsTotal()
    {
        const string later = "0001193125-18-140948";
        List<FinancialFact> facts =
        [
            .. Year(
                "0001193125-17-131403",
                2015,
                (Revenues, 1_114_710_141),
                (SalesNet, 2_119_927_841)
            ),
            .. Year(
                later,
                2015,
                (Revenues, 1_114_711_000),
                (SalesNet, 2_119_927_000),
                (CostsAndExpenses, 1_561_151_000),
                (OperatingIncome, 558_776_000),
                (Nonoperating, 76_060_000),
                (Pretax, 634_836_000)
            ),
        ];
        var totals = Judge(facts);
        // A reader that holds the first report alone shows the same figure.
        var first = RevenueOf(facts).Where(f => f.AccessionNumber != later).ToList();

        foreach (var held in new[] { RevenueOf(facts), first })
        {
            var shown = Pick(totals.Read(held));
            (shown.Value, shown.AccessionNumber).Should().Be((2_119_927_000, later));
        }
        totals
            .TotalFor(
                RevenueFiling.TryOf(first[0], out var filing) ? filing : default,
                Id(Revenues)
            )
            .Should()
            .Be(2_119_927_000);
        Pick(totals.AsOriginallyReported().Read(RevenueOf(facts)), asOriginallyReported: true)
            .Value.Should()
            .Be(1_114_710_141);
    }

    // The later filing's own sums come to the figure under the first tag, so the newest report is read.
    // Invented figures.
    [Fact]
    public void Read_ALaterReportAddsUpToTheFirstTag_KeepsItsFigure()
    {
        List<FinancialFact> facts =
        [
            .. Year(
                "0000000000-25-000001",
                2024,
                (Revenues, 10_000),
                (Contract, 100_000),
                (GrossProfit, 40_000),
                (Cost, 60_000)
            ),
            .. Year(
                "0000000000-26-000001",
                2024,
                (Revenues, 90_000),
                (GrossProfit, 35_000),
                (Cost, 55_000)
            ),
        ];

        Pick(Judge(facts).Read(RevenueOf(facts))).Value.Should().Be(90_000);
    }

    // Invented figures: a later report restates the year and states one figure, which its own sums prove.
    [Theory]
    [InlineData(41_000, 60_000)]
    [InlineData(null, null)]
    public void Read_ALaterReportProvesItsOneFigure_ShowsThatFigure(int? grossProfit, int? cost)
    {
        // With no costs of its own the first report proves nothing, and the later one alone decides.
        var proves = grossProfit != null;
        List<FinancialFact> facts =
        [
            .. Year("0000000000-25-000001", 2024, (Revenues, 10_000), (Contract, 101_000)),
            .. proves
                ? Year(
                    "0000000000-25-000001",
                    2024,
                    (GrossProfit, grossProfit.Value),
                    (Cost, cost.Value)
                )
                : [],
            .. Year(
                "0000000000-26-000001",
                2024,
                (Contract, 81_000),
                (GrossProfit, 31_000),
                (Cost, 50_000)
            ),
        ];
        var totals = Judge(facts);

        Pick(totals.Read(RevenueOf(facts))).Value.Should().Be(81_000);
        // A slice of the history that holds the first report alone shows the same figure.
        Pick(totals.Read([facts[0], facts[1]])).Value.Should().Be(81_000);
        Pick(totals.AsOriginallyReported().Read(RevenueOf(facts)), asOriginallyReported: true)
            .Value.Should()
            .Be(proves ? 101_000 : 10_000);
    }

    // Berry's third quarter of 2020: the later report tags contract revenue alone, a line above the
    // total its own costs and income still come to.
    [Fact]
    public void Read_ALaterReportsSumsContradictItsOneFigure_KeepsTheEarlierFigure()
    {
        DateOnly start = new(2020, 7, 1),
            end = new(2020, 9, 30);
        (string, decimal)[] sums =
        [
            (CostsAndExpenses, 102_409_000),
            (Nonoperating, -8_394_000),
            (Pretax, -21_054_000),
        ];
        List<FinancialFact> facts =
        [
            .. Filing(
                "0001705873-20-000054",
                start,
                end,
                [(Revenues, 89_749_000), (Contract, 101_313_000), .. sums]
            ),
            .. Filing("0001705873-21-000055", start, end, [(Contract, 101_313_000), .. sums]),
        ];
        var totals = Judge(
            facts,
            (
                "0001705873-21-000055",
                Statement(end, "3 Months Ended", 1_000, (Contract, 101_313, false))
            )
        );

        Shown(totals, facts, start, end).Should().Be(89_749_000);
    }

    // A year whose second and third quarters later reports restate while none restates the year (ATPC's
    // 2025), and one already filed on the basis its quarters were restated to later.
    [Theory]
    [InlineData(1_125_129, false)]
    [InlineData(605_090, true)]
    public void DerivedFourthQuarter_TheQuartersWereRestatedSinceTheYearWasFiled_IsWorkedOutOnOneBasis(
        int nineMonthsAsFiled,
        bool workedOut
    )
    {
        FinancialFact Of(string accession, DateOnly start, DateOnly end, decimal value, int quarter)
        {
            var fact = Filing(accession, start, end, (Contract, value)).Single();
            fact.FiscalPeriod = quarter switch
            {
                1 => SecFiscalPeriod.Q1,
                2 => SecFiscalPeriod.Q2,
                3 => SecFiscalPeriod.Q3,
                _ => SecFiscalPeriod.FullYear,
            };
            return fact;
        }
        DateOnly january = new(2025, 1, 1),
            april = new(2025, 4, 1),
            july = new(2025, 7, 1);
        List<FinancialFact> shown =
        [
            Of("0000000000-26-000001", january, new(2025, 12, 31), 1_524_262, 4),
            Of("0000000000-25-000001", january, new(2025, 3, 31), 289_037, 1),
            Of("0000000000-27-000002", april, new(2025, 6, 30), 207_029, 2),
            Of("0000000000-27-000003", july, new(2025, 9, 30), 109_024, 3),
        ];
        List<FinancialFact> removed =
        [
            Of("0000000000-25-000002", april, new(2025, 6, 30), 465_499, 2),
            Of("0000000000-25-000003", july, new(2025, 9, 30), 370_593, 3),
        ];
        var nineMonths = Of(
            "0000000000-25-000003",
            january,
            new(2025, 9, 30),
            nineMonthsAsFiled,
            3
        );

        DerivedFourthQuarter
            .Append(shown, true, [.. shown, nineMonths], removed: removed)
            .Should()
            .HaveCount(workedOut ? 5 : 4);
    }

    // Invented figures: a later report states one figure and nothing that proves it.
    [Fact]
    public void Read_ALaterReportDoesNotProveItsOneFigure_KeepsWhatEachReportShows()
    {
        List<FinancialFact> facts =
        [
            .. Year(
                "0000000000-25-000001",
                2024,
                (Revenues, 10_000),
                (Contract, 101_000),
                (GrossProfit, 41_000),
                (Cost, 60_000)
            ),
            .. Year("0000000000-26-000001", 2024, (Contract, 81_000)),
        ];
        var read = Judge(facts).Read(RevenueOf(facts));

        read.Where(f => f.AccessionNumber == "0000000000-26-000001")
            .Select(f => f.Value)
            .Should()
            .Equal(81_000);
        read.Should().NotContain(f => f.Value == 10_000);
    }

    // Invented figures: a figure below the part another filing states needs more than a gross profit, as
    // a retailer's sales line does.
    [Fact]
    public void Read_ALaterGrossProfitTiesToASmallerFigure_KeepsTheLarger()
    {
        List<FinancialFact> facts =
        [
            .. Year("0000000000-25-000001", 2024, (Revenues, 101_000), (Contract, 91_000)),
            .. Year(
                "0000000000-26-000001",
                2024,
                (Contract, 91_000),
                (GrossProfit, 31_000),
                (Cost, 60_000)
            ),
        ];

        Judge(facts).Claims.Should().BeEmpty();
        Pick(Judge(facts).Read(RevenueOf(facts))).Value.Should().Be(101_000);
    }

    // Invented figures: two reports prove the year at different totals and a third proves nothing.
    [Theory]
    [InlineData("0000000000-24-000009")]
    [InlineData("0000000000-27-000001")]
    public void Weigh_TwoProvenVersionsAndAnUnprovenFiling_ReadsTheLatestProven(string unproven)
    {
        List<FinancialFact> facts =
        [
            .. Year(
                "0000000000-25-000001",
                2024,
                (Revenues, 10_000),
                (Contract, 101_000),
                (GrossProfit, 41_000),
                (Cost, 60_000)
            ),
            .. Year(
                "0000000000-26-000001",
                2024,
                (Contract, 81_000),
                (GrossProfit, 31_000),
                (Cost, 50_000)
            ),
            .. Year(unproven, 2024, (Revenues, 12_000)),
        ];
        var totals = Judge(facts);
        var read = totals.Read(RevenueOf(facts));

        read.Should().OnlyContain(f => f.Value == 81_000);
        foreach (var fact in RevenueOf(facts).Where(f => f.Value != 81_000))
        {
            var filing = RevenueFiling.TryOf(fact, out var key) ? key : default;
            totals.TotalFor(filing, fact.FinancialConceptId).Should().Be(81_000);
            totals
                .ReplacementFor(filing, fact.FinancialConceptId)
                .AccessionNumber.Should()
                .Be("0000000000-26-000001");
        }
        totals
            .RemovedFrom(RevenueOf(facts))
            .Select(f => f.Value)
            .Should()
            .BeEquivalentTo([10_000m, 101_000m, 12_000m]);
    }

    // Invented figures: the earlier report proves its one figure, and a later one restates the year under
    // two tags without proving either. The restatement is not a part of the older figure.
    [Fact]
    public void Read_ALaterReportRestatesAnEarlierProvenFigure_KeepsTheRestatement()
    {
        List<FinancialFact> facts =
        [
            .. Year(
                "0000000000-25-000001",
                2024,
                (SalesNet, 81_000),
                (GrossProfit, 31_000),
                (Cost, 50_000)
            ),
            .. Year("0000000000-26-000001", 2024, (Contract, 83_000), (SalesNet, 84_000)),
        ];
        var totals = Judge(facts);

        totals.Claims.Should().BeEmpty();
        Pick(totals.Read(RevenueOf(facts))).Value.Should().Be(83_000);
    }

    // A quarterly report proves its own columns, never another filing's year.
    [Fact]
    public void Read_OnlyAQuarterlyReportProvesTheYear_LeavesTheAnnualFigure()
    {
        var annual = Year("0000000000-25-000001", 2024, (Revenues, 10_000));
        var interim = Year(
            "0000000000-26-000001",
            2024,
            (Revenues, 10_000),
            (Contract, 100_000),
            (GrossProfit, 40_000),
            (Cost, 60_000)
        );
        interim.ForEach(f => f.Form = DocumentType.TenQ);
        List<FinancialFact> facts = [.. annual, .. interim];

        Pick(Judge(facts).Read(RevenueOf(facts))).Value.Should().Be(10_000);
    }

    // A reader can hold the part without the total: the total stamped into another fiscal year, or left
    // out by its filter. The part is a filed figure and stays, in the original reading too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_TheTotalIsNotInTheInput_KeepsThePart(bool stampedIntoAnotherYear)
    {
        var facts = Xponential();
        var totals = Settle(facts, Statement(2025, (Contract, 314_879, true)));
        var revenue = RevenueOf(facts);
        var part = revenue.Single(f => f.FinancialConceptId == Id(Revenues));
        List<FinancialFact> held = [part];
        if (stampedIntoAnotherYear)
            held.Add(
                revenue
                    .Single(f => f.FinancialConceptId == Id(Contract))
                    .Restamped(2026, SecFiscalPeriod.FullYear)
            );

        var read = totals.Read(held);

        totals.Claims.Should().ContainSingle();
        read.Should().BeEquivalentTo(held, options => options.WithStrictOrdering());
        Pick(read).Value.Should().Be(11_092_000);
        Pick(read, asOriginallyReported: true).Value.Should().Be(11_092_000);
    }

    // Evidence on one tag reads the list from before, so the part has to stay in it.
    [Fact]
    public void Read_AProvenTotal_LeavesTheListItWasGiven()
    {
        var facts = Xponential();
        var revenue = RevenueOf(facts);
        var before = revenue.ToList();
        var totals = Settle(facts, Statement(2025, (Contract, 314_879, true)));

        var read = totals.Read(revenue);

        revenue.Should().Equal(before);
        read.Should().NotContain(f => f.FinancialConceptId == Id(Revenues));
        // Reading twice adds no second copy.
        totals.Read(read).Should().Equal(read);
    }

    // Invented: the tag that would win states two figures for the period, so neither is the total.
    [Fact]
    public void Settle_TheWinningTagStatesTwoFigures_KeepsTheFirstTag()
    {
        var facts = Year(
            "0000000000-26-000001",
            2025,
            (Revenues, 20_000),
            (Contract, 100_000),
            (Contract, 110_000),
            (GrossProfit, 40_000),
            (Cost, 60_000)
        );

        Shown(facts).Should().Be(20_000);
        Shown(facts.Where(f => f.Value != 110_000).ToList()).Should().Be(100_000);
    }

    // Interpace 2022: later filings restated the total's tag for the first two quarters. The year and each
    // proven period show the total of the latest filing that proves them.
    [Fact]
    public void Settle_TheTotalWasRestatedInsideTheYear_KeepsTheYear()
    {
        DateOnly start = new(2022, 1, 1);
        DateOnly march = new(2022, 3, 31);
        DateOnly june = new(2022, 6, 30);
        var corrected = new[]
        {
            Claimed("0001493152-23-009106", start, new(2022, 12, 31), 5_678_000, 31_838_000),
            Claimed("0001493152-23-027295", new(2022, 4, 1), june, 1_956_000, 7_395_000),
            Claimed("0001493152-23-016658", start, march, 2_454_000, 7_923_000),
        };
        List<FinancialFact> facts =
        [
            .. corrected.SelectMany(c => c.Facts),
            .. Filing("0001493152-22-022932", new(2022, 4, 1), june, (Contract, 9_351_000)),
            .. Filing("0001493152-22-013869", start, march, (Contract, 10_377_000)),
        ];

        var totals = RevenueTotalProof.Settle([.. corrected.Select(c => c.Claim)], NoStatements);

        Shown(totals, facts, start, new(2022, 12, 31)).Should().Be(31_838_000);
        Shown(totals, facts, new(2022, 4, 1), june).Should().Be(7_395_000);
        Shown(totals, facts, start, march).Should().Be(7_923_000);
    }

    // Invented: a proven year whose quarters are proven, contradicted and neither.
    [Fact]
    public void Read_TheQuartersOfAProvenYear_AreEachJudgedByTheirOwnFiling()
    {
        DateOnly start = new(2024, 1, 1);
        DateOnly march = new(2024, 3, 31);
        DateOnly june = new(2024, 6, 30);
        DateOnly september = new(2024, 9, 30);
        List<FinancialFact> facts =
        [
            .. Year(
                "0000000000-25-000001",
                2024,
                (Revenues, 10_000),
                (Contract, 100_000),
                (GrossProfit, 40_000),
                (Cost, 60_000)
            ),
            // Proven by its own filing.
            .. Filing(
                "0000000000-24-000001",
                start,
                march,
                (Revenues, 2_000),
                (Contract, 20_000),
                (GrossProfit, 8_000),
                (Cost, 12_000)
            ),
            // Its costs and income come to 25,000, which it states nowhere.
            .. Filing(
                "0000000000-24-000002",
                new(2024, 4, 1),
                june,
                (Revenues, 3_000),
                (CostsAndExpenses, 21_000),
                (OperatingIncome, 4_000)
            ),
            // Six months under the same tag would work the withheld quarter out again.
            .. Filing("0000000000-24-000002", start, june, (Revenues, 5_000)),
            // One figure and nothing to judge it by.
            .. Filing("0000000000-24-000003", new(2024, 7, 1), september, (Revenues, 2_500)),
        ];
        var totals = Judge(facts);

        Shown(totals, facts, start, new(2024, 12, 31)).Should().Be(100_000);
        Shown(totals, facts, start, march).Should().Be(20_000);
        Shown(totals, facts, new(2024, 4, 1), june).Should().BeNull();
        Shown(totals, facts, start, june).Should().BeNull();
        Shown(totals, facts, new(2024, 7, 1), september).Should().Be(2_500);
        // The as-originally-reported reading asks for what each filing states.
        Shown(totals.AsOriginallyReported(), facts, new(2024, 4, 1), june).Should().Be(3_000);
        totals
            .Comparable(
                Read(totals, facts, start, march),
                Read(totals, facts, new(2024, 7, 1), september)
            )
            .Should()
            .BeFalse();
    }

    // Invented: the quarter's own report adds up to another figure, and the next year's restates it with
    // nothing to judge it by. Neither is shown, nor a longer figure that would work the quarter out again.
    [Fact]
    public void Read_AContradictedQuarterRestatedWithoutProof_IsBlank()
    {
        DateOnly start = new(2024, 1, 1);
        DateOnly april = new(2024, 4, 1);
        DateOnly june = new(2024, 6, 30);
        List<FinancialFact> facts =
        [
            .. Year(
                "0000000000-25-000001",
                2024,
                (Revenues, 10_000),
                (Contract, 100_000),
                (GrossProfit, 40_000),
                (Cost, 60_000)
            ),
            .. Filing(
                "0000000000-24-000002",
                april,
                june,
                (Revenues, 3_000),
                (CostsAndExpenses, 21_000),
                (OperatingIncome, 4_000)
            ),
            .. Filing("0000000000-25-000002", april, june, (Revenues, 3_100)),
            .. Filing("0000000000-25-000002", april, june.AddDays(-1), (Contract, 3_050)),
            .. Filing("0000000000-25-000002", april, june, (SalesNet, 3_100)),
            .. Filing("0000000000-24-000002", start, june, (SalesNet, 5_000)),
            .. Filing("0000000000-24-000001", start, new(2024, 3, 31), (SalesNet, 1_900)),
        ];
        var read = Judge(facts).Read(RevenueOf(facts));

        read.Where(f => f.PeriodEnd == june).Should().BeEmpty();
        StatementQuarterDerivation
            .AppendDerived(read)
            .Should()
            .NotContain(f => f.PeriodStart == april && f.PeriodEnd == june);
        read.Should().Contain(f => f.Value == 1_900);
    }

    // Invented: "costs and expenses" leaves out the cost of revenue stated beside it, so the income and
    // those costs come to less than the true total.
    [Fact]
    public void Read_TheCostsLeaveOutTheCostOfRevenue_KeepsTheQuarter()
    {
        DateOnly start = new(2024, 4, 1);
        DateOnly june = new(2024, 6, 30);
        List<FinancialFact> facts =
        [
            .. Year(
                "0000000000-25-000001",
                2024,
                (Revenues, 10_000),
                (Contract, 100_000),
                (GrossProfit, 40_000),
                (Cost, 60_000)
            ),
            .. Filing(
                "0000000000-24-000002",
                start,
                june,
                (Revenues, 25_000),
                (Cost, 15_000),
                (CostsAndExpenses, 6_000),
                (OperatingIncome, 4_000)
            ),
        ];

        Shown(Judge(facts), facts, start, june).Should().Be(25_000);
    }

    // Teligent, first quarter of 2019: the part leaves, and the figure the filing's sums come to stays.
    [Fact]
    public void Read_AContradictedQuarterStatesWhatItsSumsComeTo_ShowsThatFigure()
    {
        List<FinancialFact> facts =
        [
            .. TeligentYear(),
            .. Filing(
                "0001628280-19-006554",
                new(2019, 1, 1),
                new(2019, 3, 31),
                (Revenues, 27_414_000),
                (Contract, 13_122_000),
                (CostsAndExpenses, 15_862_000),
                (OperatingIncome, -2_740_000)
            ),
        ];

        Shown(Judge(facts), facts, new(2019, 1, 1), new(2019, 3, 31)).Should().Be(13_122_000);
    }

    // InterGroup, first quarter of fiscal 2012: a later filing states its costs with the opposite sign,
    // while the quarter's own filing adds up to the figure.
    [Fact]
    public void Read_AnotherFilingAddsUpToTheFigure_KeepsIt()
    {
        DateOnly start = new(2011, 7, 1);
        DateOnly september = new(2011, 9, 30);
        List<FinancialFact> facts =
        [
            .. Claimed(
                "0001144204-12-052239",
                start,
                new(2012, 6, 30),
                57_207_000,
                56_999_000
            ).Facts,
            .. Filing(
                "0001144204-11-063719",
                start,
                september,
                (SalesNet, 14_727_000),
                (CostsAndExpenses, 11_645_000),
                (OperatingIncome, 3_082_000)
            ),
            .. Filing(
                "0001144204-12-060878",
                start,
                september,
                (Revenues, 14_727_000),
                (SalesNet, 14_727_000),
                (CostsAndExpenses, -11_645_000),
                (OperatingIncome, 3_082_000)
            ),
        ];
        var year = ClaimFor(
            "0001144204-12-052239",
            start,
            new(2012, 6, 30),
            57_207_000,
            56_999_000
        );

        Shown(Judge([year], facts), facts, start, september).Should().Be(14_727_000);
    }

    // EnPro, first quarter of 2012: other revenue is in the first tag and not in the gross profit, which
    // is no sign the larger figure is wrong.
    [Fact]
    public void Read_OnlyTheGrossProfitComesToLess_KeepsTheQuarter()
    {
        DateOnly start = new(2012, 1, 1);
        DateOnly march = new(2012, 3, 31);
        var year = Claimed(
            "0001164863-14-000006",
            start,
            new(2012, 12, 31),
            2_500_000,
            1_184_200_000
        );
        List<FinancialFact> facts =
        [
            .. year.Facts,
            .. Filing(
                "0001193125-12-221904",
                start,
                march,
                (Revenues, 312_100_000),
                (GrossProfit, 107_200_000),
                (Cost, 204_300_000)
            ),
        ];

        Shown(Judge([year.Claim], facts), facts, start, march).Should().Be(312_100_000);
    }

    // The statement line picks the total in the part's place, and names the tag the filing states.
    [Fact]
    public void PickConceptFact_ThePartGaveItsPlace_NamesTheTotalsTag()
    {
        var facts = Xponential();
        var read = Settle(facts, Statement(2025, (Contract, 314_879, false)))
            .Read(RevenueOf(facts));
        var byConcept = StatementLineFacts.PickCurrentlyReportedByConcept(
            read,
            SecFiscalPeriod.FullYear
        );

        byConcept[Id(Revenues)].Value.Should().Be(314_879_000);
        byConcept[Id(Revenues)].FinancialConceptId.Should().Be(Id(Contract));
        byConcept[Id(Contract)].Value.Should().Be(314_879_000);
    }

    // Materion's first quarters: 2018 states the total beside a part of it, 2017 only the part's tag, and
    // that filing's own cost and gross profit add up to 240.669M, not to the 16.502M.
    [Fact]
    public void Comparable_APartBesideAProvenTotal_IsRefused()
    {
        var year = MaterionFirstQuarterOf2018();
        var before = MaterionFirstQuarterOf2017();
        var totals = Judge([.. year, .. before]);
        var (shown, prior) = (Shown(totals, year), Shown(totals, before));

        totals.Comparable(shown, prior).Should().BeFalse();
        totals.Comparable(prior, shown).Should().BeFalse();
        // Only the arithmetic goes: both figures stay shown.
        (shown.Value, prior.Value)
            .Should()
            .Be((303_467_000, 16_502_000));
    }

    // Lichen: 2025 states a part beside the total, while in 2024 the same tag is the total, by the
    // filing's own gross profit and cost.
    [Fact]
    public void Comparable_ThePartsTagAddsUpInItsOwnFiling_IsAllowed()
    {
        var year = Year(
            "0001185185-26-001520",
            2025,
            (Revenues, 809_000),
            (ContractWithTax, 24_518_000),
            (GrossProfit, 9_137_000),
            (CostOfRevenue, 15_381_000),
            (OperatingExpenses, 27_206_000),
            (OperatingIncome, -18_069_000)
        );
        var before = Year(
            "0001213900-25-036244",
            2024,
            (Revenues, 41_477_000),
            (GrossProfit, 25_674_000),
            (CostOfRevenue, 15_803_000),
            (OperatingExpenses, 30_225_000),
            (OperatingIncome, -4_551_000)
        );
        var totals = Judge([.. year, .. before]);

        Shown(totals, year).Value.Should().Be(24_518_000);
        totals.Comparable(Shown(totals, year), Shown(totals, before)).Should().BeTrue();
    }

    // The same two years, the earlier one filed for several registrants: its sums can add up under the wrong
    // one, so its own statement is asked and nothing is proven while none is owned.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Comparable_OnlyTheSumsProveASharedFiling_IsRefused(bool shared)
    {
        var year = Year(
            "0001185185-26-001520",
            2025,
            (Revenues, 809_000),
            (ContractWithTax, 24_518_000),
            (GrossProfit, 9_137_000),
            (CostOfRevenue, 15_381_000),
            (OperatingExpenses, 27_206_000),
            (OperatingIncome, -18_069_000)
        );
        // The total's own tag, so neither the shown figures nor a part's tag has it asked.
        var before = Year(
            "0001213900-25-036244",
            2024,
            (ContractWithTax, 41_477_000),
            (GrossProfit, 25_674_000),
            (CostOfRevenue, 15_803_000),
            (OperatingExpenses, 30_225_000),
            (OperatingIncome, -4_551_000)
        );
        List<FinancialFact> facts = [.. year, .. before];
        var revenue = RevenueOf(facts);
        var totals = Settle(year);
        var readings = RevenueTotalProof.Readings(totals, revenue, forComparison: true);
        var sharedFilings = shared
            ? new HashSet<(Guid, string)> { (Issuer, "0001213900-25-036244") }
            : null;

        var asked = RevenueTotalProof.StatementsToAsk(
            totals,
            readings,
            revenue,
            EvidenceOf(facts),
            ConceptsById,
            sharedFilings
        );
        var weighed = RevenueTotalProof.Weigh(
            totals,
            readings,
            revenue,
            EvidenceOf(facts),
            ConceptsById,
            NoStatements,
            sharedFilings
        );

        asked.Should().HaveCount(shared ? 1 : 0);
        weighed.Comparable(Shown(weighed, year), Shown(weighed, before)).Should().Be(!shared);
    }

    // Tonix, second quarter: 2023's total is proven, 2022's is 2.399M under the part's tag. An older filing
    // states that figure under the total's tag, and a tag alone is no proof of a total.
    [Fact]
    public void Comparable_OnlyTheTotalsTagStatesTheSameFigure_IsRefused()
    {
        var year = Filing(
            "0001493152-23-028599",
            new(2023, 4, 1),
            new(2023, 6, 30),
            (Revenues, 1_601_000),
            (Contract, 3_000),
            (GrossProfit, 2_000),
            (CostOfRevenue, 1_000),
            (OperatingExpenses, 3_268_000),
            (OperatingIncome, -3_266_000)
        );
        var before = Filing(
            "0001493152-23-028599",
            new(2022, 4, 1),
            new(2022, 6, 30),
            (Revenues, 2_399_000),
            (OperatingExpenses, 4_804_000),
            (OperatingIncome, -4_804_000)
        );
        var original = Filing(
            "0001493152-22-022852",
            new(2022, 4, 1),
            new(2022, 6, 30),
            (Contract, 2_399_000)
        );
        var totals = Judge([.. year, .. before, .. original]);

        totals.Comparable(Shown(totals, year), Shown(totals, before)).Should().BeFalse();
    }

    // Sonendo's 2023 report states two cost tags that differ, so no sum ties; its statement does.
    [Fact]
    public void Comparable_OnlyTheStatementStatesTheFigure_FollowsTheStatement()
    {
        const string before = "0000950170-24-029257";
        var year = Year(
            "0000950170-25-045214",
            2024,
            (Revenues, 33_200_000),
            (Contract, 31_702_000),
            (GrossProfit, 11_842_000),
            (CostOfRevenue, 19_860_000),
            (OperatingExpenses, 41_208_000),
            (OperatingIncome, -29_366_000)
        );
        var filing = Year(
            before,
            2023,
            (Revenues, 43_865_000),
            (GrossProfit, 10_722_000),
            (CostOfRevenue, 33_143_000),
            (Cost, 31_559_000),
            (OperatingExpenses, 68_465_000),
            (OperatingIncome, -57_743_000)
        );
        List<FinancialFact> facts = [.. year, .. filing];

        Growth(Judge(facts)).Should().BeFalse();
        Growth(Judge(facts, (before, Statement(2023, (Revenues, 43_865, true))))).Should().BeTrue();

        bool Growth(ComparableRevenueTotals totals) =>
            totals.Comparable(Shown(totals, year), Shown(totals, filing));
    }

    // Invented, after the review: the earlier filing's gross profit and cost add up to the part, and its
    // own income statement marks another revenue figure as the total.
    [Fact]
    public void Comparable_TheStatementContradictsTheSums_IsRefused()
    {
        const string before = "0000000000-25-000001";
        var year = Year(
            "0000000000-26-000001",
            2025,
            (Revenues, 10_000),
            (Contract, 100_000),
            (GrossProfit, 40_000),
            (Cost, 60_000)
        );
        var filing = Year(before, 2024, (Revenues, 9_000), (GrossProfit, 4_000), (Cost, 5_000));
        List<FinancialFact> facts = [.. year, .. filing];
        var marked = Statement(2024, (Revenues, 9, false), (SalesNet, 90, true));

        Growth(Judge(facts)).Should().BeTrue();
        Growth(Judge(facts, (before, marked))).Should().BeFalse();

        bool Growth(ComparableRevenueTotals totals) =>
            totals.Comparable(Shown(totals, year), Shown(totals, filing));
    }

    // Invented: the gross profit ties to the part while the costs and expenses come to another figure, so
    // the filing's sums do not agree on what its revenue is.
    [Fact]
    public void Comparable_TheSumsDisagree_IsRefused()
    {
        var year = Year(
            "0000000000-26-000001",
            2025,
            (Revenues, 10_000),
            (Contract, 100_000),
            (GrossProfit, 40_000),
            (Cost, 60_000)
        );
        var filing = Year(
            "0000000000-25-000001",
            2024,
            (Revenues, 9_000),
            (GrossProfit, 4_000),
            (Cost, 5_000),
            (CostsAndExpenses, 70_000),
            (OperatingIncome, 20_000)
        );
        var totals = Judge([.. year, .. filing]);

        totals.Comparable(Shown(totals, year), Shown(totals, filing)).Should().BeFalse();
    }

    // Verra 2025 against 2024: a part stands beside the total in both, and both read the total.
    [Fact]
    public void Comparable_BothSidesReadTheProvenTotal_IsAllowed()
    {
        var year = Year(
            "0001193125-26-067293",
            2025,
            (Revenues, 132_969_000),
            (Contract, 979_079_000),
            (CostsAndExpenses, 740_665_000),
            (OperatingIncome, 238_414_000),
            (Nonoperating, -43_432_000),
            (Pretax, 194_982_000)
        );
        var (claim, before) = Claimed(
            "0001193125-26-067293",
            new(2024, 1, 1),
            new(2024, 12, 31),
            116_023_000,
            879_207_000
        );
        var totals = new ComparableRevenueTotals(
            [.. Settle(year).Claims, claim],
            new HashSet<RevenueFigure>()
        );

        totals.Comparable(Shown(totals, year), Shown(totals, before)).Should().BeTrue();
    }

    [Theory]
    [InlineData(Contract, "USD", true, false)]
    // Its filing proves nothing, though no filing calls this tag a part, not even under the total's own.
    [InlineData(SalesNet, "USD", true, false)]
    [InlineData(ContractWithTax, "USD", true, false)]
    [InlineData(Contract, "EUR", true, true)]
    [InlineData(Contract, "USD", false, true)]
    public void Comparable_AFigureKnownByItsFilingAndTag_FollowsTheClaim(
        string otherTag,
        string unit,
        bool sameIssuer,
        bool comparable
    )
    {
        // Invented: the first tag stands in the other filing where the claim calls "Contract" the part.
        var filing = new RevenueFiling(
            Issuer,
            "0000000000-25-000001",
            "USD",
            new(2024, 1, 1),
            new(2024, 12, 31)
        );
        var totals = new ComparableRevenueTotals(
            [
                new(
                    filing,
                    Id(Contract),
                    new HashSet<Guid> { Id(Contract) },
                    Id(ContractWithTax),
                    90,
                    100,
                    RevenueIdentities.GrossProfit,
                    NeedsStatement: false
                ),
            ],
            new HashSet<RevenueFigure>()
        );
        var other = new RevenueFigure(
            filing with
            {
                IssuerId = sameIssuer ? Issuer : Guid.NewGuid(),
                AccessionNumber = "0000000000-24-000001",
                Unit = unit,
                Start = new(2023, 1, 1),
                End = new(2023, 12, 31),
            },
            Id(otherTag)
        );

        totals
            .Comparable(new RevenueFigure(filing, Id(ContractWithTax)), other)
            .Should()
            .Be(comparable);
    }

    // Invented: the year before states one figure under the total's own tag, and its costs and gross
    // profit come to 90,000.
    [Fact]
    public void Comparable_TheTotalsTagIsContradictedByItsOwnFiling_IsRefused()
    {
        var before = Year(
            "0000000000-25-000001",
            2024,
            (Contract, 8_000),
            (GrossProfit, 40_000),
            (Cost, 50_000)
        );
        var proven = Year(
            "0000000000-26-000001",
            2025,
            (Revenues, 10_000),
            (Contract, 100_000),
            (GrossProfit, 45_000),
            (Cost, 55_000)
        );
        var totals = Judge([.. before, .. proven]);

        Shown(totals, before).Value.Should().Be(8_000);
        totals.Comparable(Shown(totals, before), Shown(totals, proven)).Should().BeFalse();
        totals
            .AsOriginallyReported()
            .Comparable(Shown(totals, before), Shown(totals, proven))
            .Should()
            .BeFalse();
    }

    // One result at a time: the part of 2017 refuses the growth it is an end of, and only that one. The
    // first quarter of 2019 states the total's tag, which proves nothing until its costs do.
    [Fact]
    public void Comparable_AWholeHistoryAtOnce_RefusesUnrelatedResults()
    {
        var part = MaterionFirstQuarterOf2017();
        var year = MaterionFirstQuarterOf2018();
        var next = Filing(
            "0001104657-20-000013",
            new(2019, 1, 1),
            new(2019, 3, 29),
            (Contract, 301_441_000)
        );
        var totals = Judge([.. part, .. year, .. next]);
        var history = new[] { part, year, next }.Select(f => Shown(totals, f)).ToList();

        totals.Comparable(history[1], history[2]).Should().BeFalse();
        // Two unproven figures are compared as filed.
        totals.Comparable(history[0], history[2]).Should().BeTrue();

        // Invented costs that come to the figure it states.
        next.AddRange(
            Filing(
                "0001104657-20-000013",
                new(2019, 1, 1),
                new(2019, 3, 29),
                (GrossProfit, 60_000_000),
                (Cost, 241_441_000)
            )
        );
        totals = Judge([.. part, .. year, .. next]);
        totals.Comparable(history[1], history[2]).Should().BeTrue();
        totals.Comparable(history[0], history[1]).Should().BeFalse();
        totals.Comparable(history).Should().BeFalse();
    }

    // Materion's second quarter of 2017 is its half year less its first quarter, both the part's tag.
    [Fact]
    public void Comparable_AWorkedOutQuarter_IsJudgedByTheFiguresItComesFrom()
    {
        var half = Filing(
            "0001104657-17-000140",
            new(2017, 1, 1),
            new(2017, 6, 30),
            (Revenues, 29_753_000)
        );
        half[0].FiscalPeriod = SecFiscalPeriod.Q2;
        var proven = MaterionFirstQuarterOf2018();
        var first = MaterionFirstQuarterOf2017();
        var totals = Judge([.. proven, .. first, .. half]);
        var worked = StatementQuarterDerivation
            .AppendDerived([.. RevenueOf(first), .. half])
            .Single(StatementQuarterDerivation.IsDerived);

        worked.Value.Should().Be(13_251_000);
        totals.Comparable(Shown(totals, proven), worked).Should().BeFalse();
        totals.Comparable(Shown(totals, first), worked).Should().BeTrue();
    }

    // The four quarters to March 2018: the second and third of 2017 read the part's tag, the others the
    // total's. One such quarter is enough to refuse the sum, and so is one under the total's tag that
    // its own filing does not prove.
    [Fact]
    public void Comparable_OneQuarterOfAWindowIsAPart_IsRefused()
    {
        var proven = MaterionFirstQuarterOf2018();
        var third = Filing(
            "0001104657-17-000160",
            new(2017, 7, 1),
            new(2017, 9, 29),
            (Revenues, 12_868_000)
        );
        var fourth = Filing(
            "0001104657-19-000007",
            new(2017, 9, 30),
            new(2017, 12, 31),
            (Contract, 308_668_000)
        );
        var totals = Judge([.. proven, .. third, .. fourth]);

        totals.Comparable([Shown(totals, proven), .. fourth, .. third]).Should().BeFalse();
        totals.Comparable([Shown(totals, proven), .. fourth]).Should().BeFalse();

        // Invented costs that come to the figure it states.
        var costs = Filing(
            "0001104657-19-000007",
            new(2017, 9, 30),
            new(2017, 12, 31),
            (GrossProfit, 60_000_000),
            (Cost, 248_668_000)
        );
        totals = Judge([.. proven, .. third, .. fourth, .. costs]);
        totals.Comparable([Shown(totals, proven), .. fourth]).Should().BeTrue();
        totals.Comparable([Shown(totals, proven), .. fourth, .. third]).Should().BeFalse();
    }

    // Invented: one tag states the year and its three quarters, but the year shown is a proven total and
    // the quarters shown are its part's tag, so the rest of the year is no quarter.
    [Fact]
    public void DerivedFourthQuarter_TheYearIsATotalAndAQuarterAPart_IsNotWorkedOut()
    {
        const string annual = "0000000000-25-000001";
        var (claim, year) = Claimed(annual, new(2024, 1, 1), new(2024, 12, 31), 60, 100);
        (DateOnly Start, DateOnly End, SecFiscalPeriod Period)[] spans =
        [
            (new(2024, 1, 1), new(2024, 3, 31), SecFiscalPeriod.Q1),
            (new(2024, 4, 1), new(2024, 6, 30), SecFiscalPeriod.Q2),
            (new(2024, 7, 1), new(2024, 9, 30), SecFiscalPeriod.Q3),
        ];
        var quarters = spans
            .SelectMany(span =>
            {
                var filed = Filing(annual, span.Start, span.End, (Revenues, 20), (SalesNet, 20));
                filed.ForEach(f => f.FiscalPeriod = span.Period);
                return filed;
            })
            .ToList();
        var stated = year.Concat(quarters)
            .Concat(Filing(annual, new(2024, 1, 1), new(2024, 12, 31), (SalesNet, 100)))
            .ToList();
        List<FinancialFact> picked =
        [
            year.Single(f => f.FinancialConceptId == Id(Contract)),
            .. quarters.Where(f => f.FinancialConceptId == Id(Revenues)),
        ];
        var totals = new ComparableRevenueTotals([claim], new HashSet<RevenueFigure>());

        DerivedFourthQuarter.Append(picked, true, stated).Should().HaveCount(5);
        DerivedFourthQuarter.Append(picked, true, stated, totals).Should().HaveCount(4);
    }

    private static readonly ILookup<
        (Guid IssuerId, string AccessionNumber),
        ReportedStatementPayload
    > NoStatements = StatementsOf();

    // Its revenue figures; the costs that prove the smaller one are invented.
    private static List<FinancialFact> TeligentYear() =>
        Year(
            "0001628280-20-004877",
            2019,
            (Revenues, 156_301_000),
            (Contract, 65_896_000),
            (GrossProfit, 24_000_000),
            (Cost, 41_896_000),
            (OperatingExpenses, 30_000_000),
            (OperatingIncome, -6_000_000)
        );

    private static List<FinancialFact> MaterionFirstQuarterOf2018() =>
        Filing(
            "0001104657-19-000039",
            new(2018, 1, 1),
            new(2018, 3, 30),
            (Revenues, 11_680_000),
            (Contract, 303_467_000),
            (GrossProfit, 58_280_000),
            (Cost, 245_187_000),
            (OperatingIncome, 13_251_000)
        );

    private static List<FinancialFact> MaterionFirstQuarterOf2017() =>
        Filing(
            "0001104657-18-000032",
            new(2017, 1, 1),
            new(2017, 3, 31),
            (Revenues, 16_502_000),
            (GrossProfit, 43_156_000),
            (CostOfGoods, 197_513_000),
            (OperatingIncome, 3_687_000)
        );

    // The verdict a reader loads over several filings, what the part's tag is in the others included.
    private static ComparableRevenueTotals Judge(
        IReadOnlyCollection<FinancialFact> facts,
        params (string Accession, ReportedStatementPayload Statement)[] statements
    )
    {
        var revenue = RevenueOf(facts);
        return Judge(
            RevenueTotalProof.Claims(
                RevenueTotalProof.Competing(revenue),
                EvidenceOf(facts),
                ConceptsById
            ),
            facts,
            statements
        );
    }

    private static ComparableRevenueTotals Judge(
        IReadOnlyCollection<RevenueTotalClaim> claims,
        IReadOnlyCollection<FinancialFact> facts,
        params (string Accession, ReportedStatementPayload Statement)[] statements
    )
    {
        var revenue = RevenueOf(facts);
        var stored = StatementsOf(statements);
        var totals = RevenueTotalProof.Settle(claims, stored);
        return RevenueTotalProof.Weigh(
            totals,
            RevenueTotalProof.Readings(totals, revenue, forComparison: true),
            revenue,
            EvidenceOf(facts),
            ConceptsById,
            stored
        );
    }

    // One exact period of a history as the alias shows it, null where nothing is left to show.
    private static FinancialFact Read(
        RevenueTotals totals,
        IReadOnlyCollection<FinancialFact> facts,
        DateOnly start,
        DateOnly end
    ) =>
        totals
            .Read(RevenueOf(facts))
            .Where(f => f.PeriodStart == start && f.PeriodEnd == end)
            .ToList()
            is { Count: > 0 } period
            ? period
                .OrderBy(f => RevenuePriority[f.AliasRankConceptId])
                .ThenByDescending(f => f.FiledDate)
                .First()
            : null;

    private static decimal? Shown(
        RevenueTotals totals,
        IReadOnlyCollection<FinancialFact> facts,
        DateOnly start,
        DateOnly end
    ) => Read(totals, facts, start, end)?.Value;

    private static ILookup<
        (Guid IssuerId, string AccessionNumber),
        ReportedStatementPayload
    > StatementsOf(params (string Accession, ReportedStatementPayload Statement)[] statements) =>
        statements.ToLookup(s => (Issuer, s.Accession), s => s.Statement);

    private static FinancialFact Shown(
        RevenueTotals totals,
        IReadOnlyCollection<FinancialFact> filing
    ) => Pick(totals.Read(RevenueOf(filing)));

    private static List<FinancialFact> EvidenceOf(IEnumerable<FinancialFact> facts) =>
        facts
            .Where(f =>
                RevenueTotalProof.EvidencePairs.Contains(ConceptsById[f.FinancialConceptId])
            )
            .ToList();

    private static List<FinancialFact> Xponential() =>
        Year(
            "0001802156-26-000016",
            2025,
            (Revenues, 11_092_000),
            (Contract, 314_879_000),
            (CostsAndExpenses, 295_031_000),
            (OperatingIncome, 19_848_000),
            (Pretax, -52_349_000)
        );

    private static List<FinancialFact> Keros() =>
        Year(
            "0001664710-26-000018",
            2025,
            (Revenues, 243_864_000),
            (Contract, 244_061_000),
            (OperatingExpenses, 176_492_000),
            (OperatingIncome, 67_569_000),
            (Nonoperating, 24_328_000),
            (Pretax, 91_897_000)
        );

    private static List<FinancialFact> LandsEnd() =>
        Filing(
            "0000950170-25-046044",
            new(2024, 2, 3),
            new(2025, 1, 31),
            (Revenues, 1_154_442_000),
            (Contract, 1_362_935_000),
            (GrossProfit, 653_345_000),
            (Cost, 709_590_000),
            (CostsAndExpenses, 602_388_000),
            (OperatingIncome, 50_957_000)
        );

    private static (RevenueTotalClaim Claim, List<FinancialFact> Facts) Claimed(
        string accession,
        DateOnly start,
        DateOnly end,
        decimal part,
        decimal total
    ) =>
        (
            ClaimFor(accession, start, end, part, total),
            Filing(accession, start, end, (Revenues, part), (Contract, total))
        );

    private static RevenueTotalClaim ClaimFor(
        string accession,
        DateOnly start,
        DateOnly end,
        decimal part,
        decimal total
    ) =>
        new(
            new RevenueFiling(Issuer, accession, "USD", start, end),
            Id(Revenues),
            new HashSet<Guid> { Id(Revenues) },
            Id(Contract),
            part,
            total,
            RevenueIdentities.GrossProfit,
            NeedsStatement: false
        );

    // What the alias shows for the one period the facts state, once the verdict is read.
    private static decimal Shown(
        IReadOnlyCollection<FinancialFact> facts,
        params ReportedStatementPayload[] statements
    ) => Pick(Settle(facts, statements).Read(RevenueOf(facts))).Value;

    private static FinancialFact Pick(
        IReadOnlyCollection<FinancialFact> revenue,
        bool asOriginallyReported = false
    ) => FinancialFactSeriesShaper.PickBestFact(revenue, RevenuePriority, asOriginallyReported);

    private static RevenueTotals Settle(
        IReadOnlyCollection<FinancialFact> facts,
        params ReportedStatementPayload[] statements
    )
    {
        var revenue = RevenueOf(facts);
        return RevenueTotalProof.Settle(
            RevenueTotalProof.Claims(
                RevenueTotalProof.Competing(revenue),
                EvidenceOf(facts),
                ConceptsById
            ),
            StatementsOf([.. statements.Select(s => (facts.First().AccessionNumber, s))])
        );
    }

    private static List<FinancialFact> RevenueOf(IEnumerable<FinancialFact> facts) =>
        facts.Where(f => RevenuePriority.ContainsKey(f.FinancialConceptId)).ToList();

    private static Guid Id(string tag, FactTaxonomy taxonomy = FactTaxonomy.UsGaap) =>
        ConceptsById.Single(c => c.Value == (taxonomy, tag)).Key;

    private static List<FinancialFact> Year(
        string accession,
        int year,
        params (string Tag, decimal Value)[] figures
    ) => Filing(accession, new(year, 1, 1), new(year, 12, 31), figures);

    private static List<FinancialFact> Filing(
        string accession,
        DateOnly start,
        DateOnly end,
        params (string Tag, decimal Value)[] figures
    )
    {
        var annual = end.DayNumber - start.DayNumber > 300;
        // An SEC accession carries its filing year, which orders a period's filings.
        var filed = new DateOnly(2000 + int.Parse(accession.Split('-')[1]), 3, 1);
        return figures
            .Select(figure => new FinancialFact
            {
                EquityIssuerId = Issuer,
                FinancialConceptId = Id(figure.Tag),
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = start,
                PeriodEnd = end,
                Value = figure.Value,
                FiscalYear = start.Year,
                FiscalPeriod = annual ? SecFiscalPeriod.FullYear : SecFiscalPeriod.Q1,
                Form = annual ? DocumentType.TenK : DocumentType.TenQ,
                FiledDate = filed,
                AccessionNumber = accession,
                DimensionsKey = "",
            })
            .ToList();
    }

    private static ReportedStatementPayload Statement(
        int year,
        params (string Tag, decimal Thousands, bool IsTotal)[] rows
    ) => Statement(new(year, 12, 31), "12 Months Ended", 1_000, rows);

    private static ReportedStatementPayload Statement(
        DateOnly end,
        string duration,
        long scale,
        params (string Tag, decimal Value, bool IsTotal)[] rows
    ) =>
        new()
        {
            Columns =
            [
                new()
                {
                    PeriodEnd = end,
                    Duration = duration,
                    Scale = scale,
                    Currency = "USD",
                },
            ],
            Rows = rows.Select(row => new ReportedStatementRow
                {
                    Label = row.Tag,
                    Taxonomy = "us-gaap",
                    Concept = row.Tag,
                    IsTotal = row.IsTotal,
                    Values = [row.Value],
                })
                .ToList(),
        };
}
