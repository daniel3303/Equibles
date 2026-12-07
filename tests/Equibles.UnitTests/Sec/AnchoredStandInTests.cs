using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Labelled stand-ins from a company's anchored lines. The capital expenditures figures are Legrand's, in EUR
/// millions: the IFRS line that includes intangibles for FY2020 to FY2022, then its own line
/// <c>legrand:AcquisitionActifsImmobilises</c> (FY2023 222.5, FY2024 210.3, FY2025 221.1), which its reports anchor
/// under IFRS purchases of every non-current asset and over property purchases. A balance figure is made up.
/// </summary>
public class AnchoredStandInTests
{
    private static readonly AnchoredStandIn Capex = AnchoredStandIns.CapitalExpenditures;

    private static readonly AnchoredStandIn Balance = Capex with
    {
        ConceptId = Guid.NewGuid(),
        PeriodType = FactPeriodType.Instant,
        CombinedIfrsTag = null,
        ReadsSize = false,
    };

    private static readonly Guid PropertyPurchases = Guid.NewGuid();
    private static readonly Guid Combined = Guid.NewGuid();
    private static readonly Guid LegrandLine = Guid.NewGuid();
    private static readonly Guid OtherLine = Guid.NewGuid();
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid FiscalYear2025Report = Guid.NewGuid();
    private static readonly Guid FiscalYear2024Report = Guid.NewGuid();

    // The alias's own order: property purchases first, the line that includes intangibles last.
    private static readonly Dictionary<Guid, int> FamilyPriority = new()
    {
        [PropertyPurchases] = 2,
        [Combined] = 3,
    };

    private static readonly HashSet<Guid> CombinedIds = [Combined];

    private static FinancialFact Year(
        Guid concept,
        int year,
        decimal millions,
        Guid? document = null
    ) =>
        new()
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = concept,
            DocumentId = document ?? FiscalYear2025Report,
            Unit = "EUR",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            Value = millions * 1_000_000m,
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            FiledDate = new DateOnly(2026, 4, 9),
            DimensionsKey = "",
        };

    private static FinancialFact FirstQuarter(Guid concept, int year, decimal millions)
    {
        var quarter = Year(concept, year, millions);
        quarter.PeriodEnd = new DateOnly(year, 3, 31);
        quarter.FiscalPeriod = SecFiscalPeriod.Q1;
        return quarter;
    }

    private static FinancialFact YearEnd(Guid concept, int year, decimal millions)
    {
        var balance = Year(concept, year, millions);
        balance.PeriodType = FactPeriodType.Instant;
        balance.PeriodStart = balance.PeriodEnd;
        return balance;
    }

    private static IEnumerable<(int, decimal, bool)> Read(IEnumerable<FinancialFact> facts) =>
        facts.Select(f => (f.FiscalYear, f.Value / 1_000_000m, Capex.IsStandIn(f)));

    [Fact]
    public void FromAnchored_LegrandLine_ReadsOneFigurePerPeriodAsAStandIn()
    {
        var standIns = Capex.FromAnchored([
            Year(LegrandLine, 2025, 221.1m),
            Year(LegrandLine, 2024, 210.3m),
        ]);

        Read(standIns).Should().BeEquivalentTo([(2025, 221.1m, true), (2024, 210.3m, true)]);
    }

    // A company may tag its payments negative; a purchases line states payments, so it reads as their size.
    [Fact]
    public void FromAnchored_NegativePurchasesLine_ReadsItsSize()
    {
        Capex
            .FromAnchored([Year(LegrandLine, 2025, -333.7m)])
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(333_700_000m);
    }

    [Fact]
    public void FromAnchored_NegativeLineOfADefinitionThatKeepsTheSign_GivesNone()
    {
        Balance.FromAnchored([YearEnd(LegrandLine, 2025, -10m)]).Should().BeEmpty();
    }

    [Fact]
    public void FromAnchored_TwoLinesDisagreeingInOneReport_GiveNoFigure()
    {
        Capex
            .FromAnchored([Year(LegrandLine, 2025, 221.1m), Year(OtherLine, 2025, 180m)])
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void FromAnchored_TwoLinesStatingOneFigure_GiveOne()
    {
        Capex
            .FromAnchored([Year(LegrandLine, 2025, 1273m), Year(OtherLine, 2025, 1273m)])
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(1_273_000_000m);
    }

    // Each report gives its own figure, so a statement reads the newest filing's as it reads any concept's.
    [Fact]
    public void FromAnchored_TwoReportsStatingOneYear_GiveOneFigureEach()
    {
        Capex
            .FromAnchored([
                Year(LegrandLine, 2024, 210.3m, FiscalYear2025Report),
                Year(LegrandLine, 2024, 210.3m, FiscalYear2024Report),
            ])
            .Select(f => f.DocumentId)
            .Should()
            .BeEquivalentTo([FiscalYear2025Report, FiscalYear2024Report]);
    }

    // A stand-in copies the filed fact, so the EF-tracked row keeps its own concept and sign.
    [Fact]
    public void FromAnchored_LeavesTheFiledFactUntouched()
    {
        var filed = Year(LegrandLine, 2025, -221.1m);

        Capex.FromAnchored([filed]);

        filed.FinancialConceptId.Should().Be(LegrandLine);
        filed.Value.Should().Be(-221_100_000m);
    }

    // FY2021 and FY2022 read the IFRS line that includes intangibles, now labelled; FY2024 and FY2025 read Legrand's
    // own line; a year that states property purchases keeps them, and the own line's FY2022 yields to the IFRS line.
    [Fact]
    public void Fold_LegrandHistory_ReadsEachYearFromOneLineAndLabelsBothStandIns()
    {
        var family = new[]
        {
            Year(Combined, 2022, 177.6m),
            Year(Combined, 2021, 139.9m),
            Year(PropertyPurchases, 2023, 150.0m),
        };
        var anchored = Capex.FromAnchored([
            Year(LegrandLine, 2025, 221.1m),
            Year(LegrandLine, 2024, 210.3m),
            Year(LegrandLine, 2023, 222.5m),
            Year(LegrandLine, 2022, 177.6m),
        ]);

        var (facts, priority) = Capex.Fold(family, anchored, FamilyPriority, CombinedIds);

        facts.Should().NotContain(f => f.FinancialConceptId == Combined);
        Read(facts)
            .Should()
            .BeEquivalentTo([
                (2021, 139.9m, true),
                (2022, 177.6m, true),
                (2023, 150.0m, false),
                (2024, 210.3m, true),
                (2025, 221.1m, true),
            ]);
        priority[Capex.ConceptId].Should().Be(int.MaxValue);
    }

    // The IFRS line already answered every period it states; relabelling it never takes a period away, and the pick
    // still reads property purchases first where both state one.
    [Fact]
    public void Fold_CombinedLineInAYearPropertyPurchasesStatePartly_KeepsEveryPeriod()
    {
        var family = new[]
        {
            Year(Combined, 2023, 400m),
            FirstQuarter(PropertyPurchases, 2023, 60m),
        };

        var (facts, priority) = Capex.Fold(family, [], FamilyPriority, CombinedIds);

        facts
            .Select(f => (f.FiscalPeriod, f.Value / 1_000_000m, Capex.IsStandIn(f)))
            .Should()
            .BeEquivalentTo([
                (SecFiscalPeriod.FullYear, 400m, true),
                (SecFiscalPeriod.Q1, 60m, false),
            ]);
        priority[Capex.ConceptId].Should().BeGreaterThan(priority[PropertyPurchases]);
    }

    [Fact]
    public void Fold_NoStandIns_ReturnsTheFamilyAsIs()
    {
        var family = new[] { Year(PropertyPurchases, 2025, 150m) };

        var (facts, priority) = Capex.Fold(family, [], FamilyPriority, CombinedIds);

        facts.Should().BeEquivalentTo(family);
        priority.Should().NotContainKey(Capex.ConceptId);
    }

    // After a stated year, the next year's quarters wait for its annual figure: a stand-in quarter would vanish when
    // the company's stated annual arrived.
    [Fact]
    public void Fold_QuarterAfterAStatedYear_WaitsForItsAnnualFigure()
    {
        var (facts, _) = Capex.Fold(
            [Year(PropertyPurchases, 2024, 150m)],
            Capex.FromAnchored([FirstQuarter(LegrandLine, 2025, 50m)]),
            FamilyPriority,
            CombinedIds
        );

        facts.Should().NotContain(f => Capex.IsStandIn(f));
    }

    // A balance closes its year at the year-end instant, so a later year's balance follows a stated year.
    [Fact]
    public void Fold_BalanceDefinition_FillsTheYearsTheAliasLeavesEmpty()
    {
        var stated = YearEnd(PropertyPurchases, 2024, 90m);

        var (facts, _) = Balance.Fold(
            [stated],
            Balance.FromAnchored([
                YearEnd(LegrandLine, 2025, 120m),
                YearEnd(LegrandLine, 2024, 95m),
            ]),
            FamilyPriority,
            new HashSet<Guid>()
        );

        facts
            .Select(f => (f.FiscalYear, f.Value / 1_000_000m, Balance.IsStandIn(f)))
            .Should()
            .BeEquivalentTo([(2024, 90m, false), (2025, 120m, true)]);
    }

    [Fact]
    public void ForStatement_AddsTheYearsStandInsAndDropsTheCombinedLine()
    {
        var statement = new[] { Year(Combined, 2022, 177.6m), Year(Combined, 2021, 139.9m) };
        var (folded, _) = Capex.Fold(statement, [], FamilyPriority, CombinedIds);

        var facts = Capex.ForStatement([statement[0]], 2022, folded, CombinedIds);

        Read(facts).Should().BeEquivalentTo([(2022, 177.6m, true)]);
    }

    // The IFRS line keeps the years property purchases leave empty, but a year-end property purchases state is no
    // stand-in's, so a reader marking by period end marks only the stand-in's own periods.
    [Fact]
    public void AnsweredPeriodEnds_LeavesOutEndsAStatedFigureShares()
    {
        var (folded, _) = Capex.Fold(
            [
                Year(Combined, 2022, 177.6m),
                Year(Combined, 2023, 400m),
                FirstQuarter(Combined, 2023, 80m),
                FirstQuarter(PropertyPurchases, 2023, 60m),
                Year(PropertyPurchases, 2024, 150m),
                Year(Combined, 2024, 500m),
            ],
            [],
            FamilyPriority,
            CombinedIds
        );

        Capex
            .AnsweredPeriodEnds(folded)
            .Should()
            .BeEquivalentTo([new DateOnly(2022, 12, 31), new DateOnly(2023, 12, 31)]);
    }

    // A balance sheet loaded by its date keeps the facts of its latest date, so a later stand-in of the same fiscal
    // year would push every stated line out: it takes only the stand-ins of its own date.
    [Fact]
    public void ForStatement_DatedBalanceSheet_TakesOnlyThatDatesStandIns()
    {
        var midYear = YearEnd(LegrandLine, 2024, 80m);
        midYear.PeriodStart = midYear.PeriodEnd = new DateOnly(2024, 6, 30);
        midYear.FiscalPeriod = SecFiscalPeriod.Q2;
        var (folded, _) = Balance.Fold(
            [],
            Balance.FromAnchored([midYear, YearEnd(LegrandLine, 2024, 95m)]),
            FamilyPriority,
            new HashSet<Guid>()
        );

        var facts = Balance.ForStatement(
            [],
            2024,
            folded,
            new HashSet<Guid>(),
            balanceSheetDate: new DateOnly(2024, 6, 30)
        );

        facts.Should().ContainSingle().Which.Value.Should().Be(80_000_000m);
    }

    // Share counts a host states for a definition that reads no anchors. Schneider Electric's 2025-12-31 notice:
    // 577,122,512 shares issued less 14,899,626 votes that cannot be cast. The other issuer's count is made up.
    private static readonly AnchoredStandIn Shares = AnchoredStandIns.SharesOutstanding;

    private static FinancialFact Notice(Guid issuer, decimal shares, DateOnly filed)
    {
        var notice = YearEnd(Guid.Empty, 2025, 0m);
        notice.EquityIssuerId = issuer;
        notice.DocumentId = null;
        notice.Unit = "shares";
        notice.Value = shares;
        notice.FiledDate = filed;
        return notice;
    }

    [Fact]
    public void FromStated_TwoIssuersOnOneDate_ReadOneStandInEach()
    {
        var schneider = Guid.NewGuid();

        var standIns = Shares.FromStated([
            Notice(Issuer, 262_096_701m, new DateOnly(2026, 1, 12)),
            Notice(schneider, 562_222_886m, new DateOnly(2026, 2, 27)),
            Notice(schneider, 562_222_886m, new DateOnly(2026, 2, 27)),
        ]);

        standIns
            .Select(f => (f.EquityIssuerId, f.Value, Shares.IsStandIn(f)))
            .Should()
            .BeEquivalentTo([(Issuer, 262_096_701m, true), (schneider, 562_222_886m, true)]);
    }

    [Fact]
    public void FromStated_TwoCountsForOneIssuerAndDate_GiveNone()
    {
        var standIns = Shares.FromStated([
            Notice(Issuer, 262_096_701m, new DateOnly(2026, 1, 12)),
            Notice(Issuer, 262_100_000m, new DateOnly(2026, 1, 20)),
        ]);

        standIns.Should().BeEmpty();
    }

    [Fact]
    public void FromStated_ACountOfAnotherPeriodType_GivesNone()
    {
        var flow = Notice(Issuer, 262_096_701m, new DateOnly(2026, 1, 12));
        flow.PeriodType = FactPeriodType.Duration;
        flow.PeriodStart = new DateOnly(2025, 1, 1);

        Shares.FromStated([flow]).Should().BeEmpty();
    }
}
