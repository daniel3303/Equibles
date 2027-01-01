using System.Text.Json;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The presented-line stand-ins fold by period: they fill only a period no figure of the alias ends on or is stamped
/// for, so no stated figure moves, and a reclassification date reads the balance sheet's own short-term debt line.
/// The figures are Chevron's and Alphabet's, in USD millions, as their filings tag them.
/// </summary>
public class PresentedStandInFoldTests
{
    private static readonly AnchoredStandIn Interest = AnchoredStandIns.InterestExpense;
    private static readonly AnchoredStandIn Property = AnchoredStandIns.PropertyPlantAndEquipment;
    private static readonly AnchoredStandIn DebtWithLeases =
        AnchoredStandIns.LongTermDebtWithLeases;
    private static readonly AnchoredStandIn ShortTermDebt =
        AnchoredStandIns.ShortTermDebtWithLeases;

    private static readonly Guid Chevron = Guid.NewGuid();
    private static readonly Guid InterestExpenseTag = Guid.NewGuid();
    private static readonly Guid InterestExpenseDebtTag = Guid.NewGuid();
    private static readonly Guid DebtCurrent = Guid.NewGuid();
    private static readonly Guid LongTermDebtCurrent = Guid.NewGuid();
    private static readonly Guid ShortTermBorrowings = Guid.NewGuid();
    private static readonly Guid PropertyNet = Guid.NewGuid();
    private static readonly Guid PropertyWithLeases = Guid.NewGuid();

    private const string AnnualReport2025 = "0000093410-26-000078";

    private static FinancialFact Flow(
        Guid concept,
        DateOnly start,
        DateOnly end,
        decimal millions,
        int fiscalYear,
        SecFiscalPeriod period,
        string accession = AnnualReport2025
    ) =>
        new()
        {
            EquityIssuerId = Chevron,
            FinancialConceptId = concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = millions * 1_000_000m,
            FiscalYear = fiscalYear,
            FiscalPeriod = period,
            Form = DocumentType.TenK,
            FiledDate = new DateOnly(2026, 2, 20),
            AccessionNumber = accession,
            DimensionsKey = "",
        };

    private static FinancialFact Year(Guid concept, int year, decimal millions, int fiscalYear) =>
        Flow(
            concept,
            new DateOnly(year, 1, 1),
            new DateOnly(year, 12, 31),
            millions,
            fiscalYear,
            SecFiscalPeriod.FullYear
        );

    private static ILookup<(Guid EquityIssuerId, DateOnly PeriodEnd), decimal> Reclassified(
        DateOnly date,
        decimal millions
    ) => new[] { millions * 1_000_000m }.ToLookup(_ => (Chevron, date));

    private static FinancialFact Balance(
        Guid concept,
        DateOnly date,
        decimal millions,
        string accession = AnnualReport2025
    ) =>
        new()
        {
            EquityIssuerId = Chevron,
            FinancialConceptId = concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = date,
            PeriodEnd = date,
            Value = millions * 1_000_000m,
            FiscalYear = date.Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TenK,
            FiledDate = new DateOnly(2026, 2, 20),
            AccessionNumber = accession,
            DimensionsKey = "",
        };

    private static (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        AnchoredStandIn standIn,
        IReadOnlyCollection<FinancialFact> family,
        IReadOnlyCollection<FinancialFact> presented,
        Dictionary<Guid, int> priority,
        IReadOnlySet<AnchoredStandIn.FactKey> dropped = null
    ) =>
        standIn.Fold(
            family,
            standIn.FromPresented(presented),
            priority,
            new HashSet<Guid>(),
            dropped
        );

    // Chevron tags only InterestExpenseDebt, so its interest expense read nothing: FY2025 1,217, FY2024 594.
    [Fact]
    public void Fold_AFilerWhoseAliasStatesNothing_ReadsItsPresentedInterestLine()
    {
        var (facts, priority) = Fold(
            Interest,
            [],
            [
                Year(InterestExpenseDebtTag, 2025, 1_217m, 2025),
                Year(InterestExpenseDebtTag, 2024, 594m, 2025),
            ],
            new Dictionary<Guid, int> { [InterestExpenseTag] = 0 }
        );

        facts
            .Select(f => (f.PeriodEnd.Year, f.Value / 1_000_000m))
            .Should()
            .BeEquivalentTo([(2025, 1_217m), (2024, 594m)]);
        facts.Should().OnlyContain(f => Interest.IsStandIn(f));
        priority[Interest.ConceptId].Should().Be(int.MaxValue);
        FinancialFactSeriesShaper.PickBestFact(facts, priority).Value.Should().Be(1_217_000_000m);
    }

    // A filer that states FY2024 under a primary rung keeps that figure: the stand-in fills FY2025 alone.
    [Fact]
    public void Fold_APeriodTheAliasStates_KeepsTheStatedFigure()
    {
        var stated = Year(InterestExpenseTag, 2024, 600m, 2024);

        var (facts, _) = Fold(
            Interest,
            [stated],
            [
                Year(InterestExpenseDebtTag, 2025, 1_217m, 2025),
                Year(InterestExpenseDebtTag, 2024, 594m, 2025),
            ],
            new Dictionary<Guid, int> { [InterestExpenseTag] = 0 }
        );

        facts.Should().Contain(stated);
        facts
            .Where(f => Interest.IsStandIn(f))
            .Should()
            .ContainSingle()
            .Which.PeriodEnd.Should()
            .Be(new DateOnly(2025, 12, 31));
    }

    // A bucket's pick reads its latest period end, so a stand-in ending later in a bucket the alias states (here
    // through a comparative its own filing stamps FY2025) would replace the stated figure; it never enters.
    [Fact]
    public void Fold_ABucketTheAliasStates_TakesNoStandInEndingLater()
    {
        var comparative = Year(InterestExpenseTag, 2024, 600m, 2025);

        var (facts, priority) = Fold(
            Interest,
            [comparative],
            [Year(InterestExpenseDebtTag, 2025, 1_217m, 2025)],
            new Dictionary<Guid, int> { [InterestExpenseTag] = 0 }
        );

        facts.Should().Equal(comparative);
        priority.Should().NotContainKey(Interest.ConceptId);
    }

    // Alphabet states PropertyPlantAndEquipmentNet through 31 March 2025 (185,062M), then its combined line
    // (31 December 2025: 246,597M): the stated date keeps its figure, the later one reads the labelled stand-in.
    [Fact]
    public void Fold_PropertyDatesTheAliasLeavesEmpty_ReadTheLabelledCombinedLine()
    {
        var march = new DateOnly(2025, 3, 31);
        var december = new DateOnly(2025, 12, 31);
        var stated = Balance(PropertyNet, march, 185_062m);

        var (facts, priority) = Fold(
            Property,
            [stated],
            [
                Balance(PropertyWithLeases, march, 185_100m),
                Balance(PropertyWithLeases, december, 246_597m),
            ],
            new Dictionary<Guid, int> { [PropertyNet] = 0 }
        );

        var picked = FinancialFactSeriesShaper
            .PickPerDate(facts, priority)
            .ToDictionary(f => f.PeriodEnd, f => f.Value / 1_000_000m);
        picked
            .Should()
            .Equal(new Dictionary<DateOnly, decimal> { [march] = 185_062m, [december] = 246_597m });
        var standIn = facts.Single(f => f.PeriodEnd == december);
        AnchoredStandIns.LabelOf(standIn).Should().Be(Property);
        AnchoredStandIns.MarkerFor(standIn).Should().Be("(incl. finance leases)");
        AnchoredStandIns.IncludesFinanceLeases(AnchoredStandIns.LabelOf(standIn)).Should().BeTrue();
    }

    [Fact]
    public void LabelOf_TheInterestStandIn_IsUnmarked()
    {
        var (facts, _) = Fold(
            Interest,
            [],
            [Year(InterestExpenseDebtTag, 2025, 1_217m, 2025)],
            new Dictionary<Guid, int>()
        );

        var standIn = facts.Single();
        AnchoredStandIns.Of(standIn).Should().Be(Interest);
        AnchoredStandIns.LabelOf(standIn).Should().BeNull();
        AnchoredStandIns.NoteFor(standIn).Should().BeNull();
        AnchoredStandIns.MarkerFor(standIn).Should().BeNull();
    }

    // Long-term debt folds its by-type sums first, then the presented line, which fills only what they leave.
    [Fact]
    public void ForAll_LongTermDebt_FoldsTheByTypeSumsBeforeThePresentedLine()
    {
        FinancialConceptAliases.TryResolve("long-term-debt", out var family);

        AnchoredStandIns
            .ForAll(family)
            .Should()
            .Equal(AnchoredStandIns.LongTermDebt, DebtWithLeases);
    }

    // The tag that names accounts receivable alone reads a date before the tags that combine them with others.
    [Fact]
    public void ForAll_AccountsReceivable_FoldsThePlainTagBeforeTheCombinedOnes()
    {
        FinancialConceptAliases.TryResolve("accounts-receivable", out var family);

        AnchoredStandIns
            .ForAll(family)
            .Should()
            .Equal(AnchoredStandIns.AccountsReceivable, AnchoredStandIns.CombinedReceivables);
    }

    // The amounts are Pentair's (30 September 2026: 500.6M, 31 December 2025: 673.2M) and a stated 700M is made up: the
    // stated date keeps its figure, the plain tag fills its date unmarked and the combined tag the last one, labelled.
    [Fact]
    public void Fold_ReceivablesDates_ReadTheChainThenThePlainThenTheCombinedLine()
    {
        var december = new DateOnly(2025, 12, 31);
        var june = new DateOnly(2026, 6, 30);
        var september = new DateOnly(2026, 9, 30);
        var stated = Balance(Guid.NewGuid(), december, 700m);
        var plainTag = Guid.NewGuid();
        var combinedTag = Guid.NewGuid();

        var (withPlain, priority) = Fold(
            AnchoredStandIns.AccountsReceivable,
            [stated],
            [Balance(plainTag, december, 673.2m), Balance(plainTag, june, 600m)],
            new Dictionary<Guid, int> { [stated.FinancialConceptId] = 0 }
        );
        var (facts, _) = Fold(
            AnchoredStandIns.CombinedReceivables,
            withPlain,
            [
                Balance(combinedTag, december, 673.2m),
                Balance(combinedTag, june, 650m),
                Balance(combinedTag, september, 500.6m),
            ],
            priority
        );

        facts
            .Select(f => (f.PeriodEnd, f.Value / 1_000_000m, Marker: AnchoredStandIns.MarkerFor(f)))
            .Should()
            .BeEquivalentTo([
                (december, 700m, null),
                (june, 600m, null),
                (september, 500.6m, AnchoredStandIns.CombinedReceivables.Marker),
            ]);
        AnchoredStandIns
            .LabelOf(facts.Single(f => f.PeriodEnd == september))
            .Should()
            .Be(AnchoredStandIns.CombinedReceivables);
    }

    [Fact]
    public void Fold_ADateAnEarlierDefinitionFilled_TakesNoPresentedLine()
    {
        var december = new DateOnly(2025, 12, 31);
        var byType = Balance(AnchoredStandIns.LongTermDebt.ConceptId, december, 39_000m);

        var (facts, _) = Fold(
            DebtWithLeases,
            [byType],
            [Balance(Guid.NewGuid(), december, 39_781m)],
            new Dictionary<Guid, int>()
        );

        facts.Should().Equal(byType);
    }

    // Chevron's DebtCurrent (31 December 2025: 10,918M) and LongTermDebtCurrent (2,345M) are note figures that
    // still hold the 9,941M it reclassifies as long-term debt; its balance sheet shows short-term debt of 977M.
    [Fact]
    public void Fold_AReclassificationDate_ReadsTheBalanceSheetsShortTermDebtLine()
    {
        var december = new DateOnly(2025, 12, 31);
        var facts = new[]
        {
            Balance(DebtCurrent, december, 10_918m),
            Balance(LongTermDebtCurrent, december, 2_345m),
            Balance(ShortTermBorrowings, december, 977m),
        };
        var tags = new Dictionary<Guid, string>
        {
            [DebtCurrent] = "DebtCurrent",
            [LongTermDebtCurrent] = "LongTermDebtCurrent",
            [ShortTermBorrowings] = "ShortTermBorrowings",
        };
        var balanceSheet = JsonSerializer.Deserialize<ReportedStatementPayload>(
            File.ReadAllText(
                Path.Combine(
                    "TestAssets",
                    "ReportedStatements",
                    "Presented",
                    "cvx-10k-2025-balance.json"
                )
            )
        );
        var priority = new Dictionary<Guid, int>
        {
            [DebtCurrent] = 0,
            [LongTermDebtCurrent] = 1,
            [ShortTermBorrowings] = 2,
        };
        FinancialFactSeriesShaper
            .PickPerDate(facts, priority)
            .Single()
            .Value.Should()
            .Be(10_918_000_000m);

        var dropped = AnchoredStandIn.UnpresentedOnReclassification(
            facts,
            f =>
                f.AccessionNumber == AnnualReport2025
                    ? PresentedLine.Shows(balanceSheet, tags[f.FinancialConceptId], f, 1_000_000)
                    : null,
            Reclassified(december, 9_941m)
        );
        var (folded, foldedPriority) = Fold(ShortTermDebt, facts, [], priority, dropped);

        FinancialFactSeriesShaper
            .PickPerDate(folded, foldedPriority)
            .Single()
            .Value.Should()
            .Be(977_000_000m);
    }

    // A date no balance sheet presents keeps every figure: dropping them all would leave the alias blank.
    [Fact]
    public void UnpresentedOnReclassification_ADateNoBalanceSheetPresents_DropsNothing()
    {
        var december = new DateOnly(2025, 12, 31);
        var facts = new[]
        {
            Balance(DebtCurrent, december, 10_918m),
            Balance(LongTermDebtCurrent, december, 2_345m, accession: "unread"),
        };

        AnchoredStandIn
            .UnpresentedOnReclassification(
                facts,
                f => f.AccessionNumber == AnnualReport2025 ? false : null,
                Reclassified(december, 9_941m)
            )
            .Should()
            .BeEmpty();
    }

    // A note total that is not the face figure plus the reclassified amount stays: a filer whose DebtCurrent
    // (19.3M) sums every debt line of its balance sheet, which prints a term loan's current portion (0.98M) and
    // reclassifies 0.16M, keeps its figures; only the gross before the reclassification proves the face is net of it.
    [Fact]
    public void UnpresentedOnReclassification_ATotalThatIsNotTheFacePlusTheAmount_DropsNothing()
    {
        var december = new DateOnly(2023, 12, 31);
        var facts = new[]
        {
            Balance(DebtCurrent, december, 19.325487m),
            Balance(LongTermDebtCurrent, december, 0.980651m),
        };

        AnchoredStandIn
            .UnpresentedOnReclassification(
                facts,
                f => f.FinancialConceptId == LongTermDebtCurrent,
                Reclassified(december, 0.158316m)
            )
            .Should()
            .BeEmpty();
    }

    // Brunswick's balance sheet presents its DebtCurrent (1 April 2023: 89.8M), which holds none of the 0.2M it tags as
    // refinanced: an amount within the rounding the rule allows never makes a figure the sum of itself.
    [Fact]
    public void UnpresentedOnReclassification_AnAmountWithinTheRounding_DropsNothing()
    {
        var april = new DateOnly(2023, 4, 1);
        var facts = new[]
        {
            Balance(DebtCurrent, april, 89.8m),
            Balance(LongTermDebtCurrent, april, 89.8m),
        };

        AnchoredStandIn
            .UnpresentedOnReclassification(
                facts,
                f => f.FinancialConceptId == DebtCurrent,
                Reclassified(april, 0.2m)
            )
            .Should()
            .BeEmpty();
    }

    // Chevron's 2018 10-K (no balance sheet stored) tags 15,626M of current debt and 4,999M of maturities for 31 December
    // 2018; its 2019 10-K shows 5,726M for that date and reclassifies 9,900M. A filing after it is not judged by it.
    [Theory]
    [InlineData(false, 2019, 1)]
    [InlineData(true, 2019, 3)]
    [InlineData(true, 2021, 1)]
    public void UnpresentedOnReclassification_AFilingWithoutABalanceSheet_IsJudgedOnlyByALaterOne(
        bool readsLaterFilings,
        int filedYear,
        int dropped
    )
    {
        var december = new DateOnly(2018, 12, 31);
        FinancialFact Filed(Guid concept, decimal millions, string accession, int year)
        {
            var fact = Balance(concept, december, millions, accession: accession);
            fact.FiledDate = new DateOnly(year, 2, 21);
            return fact;
        }
        var sameLine = Filed(ShortTermBorrowings, 5_726m, "unread", filedYear);
        var facts = new[]
        {
            Filed(DebtCurrent, 15_626m, "unread", filedYear),
            Filed(LongTermDebtCurrent, 4_999m, "unread", filedYear),
            sameLine,
            Filed(DebtCurrent, 15_626m, AnnualReport2025, 2020),
            Filed(ShortTermBorrowings, 5_726m, AnnualReport2025, 2020),
        };

        AnchoredStandIn
            .UnpresentedOnReclassification(
                facts,
                f =>
                    f.AccessionNumber == AnnualReport2025
                        ? f.FinancialConceptId == ShortTermBorrowings
                        : null,
                Reclassified(december, 9_900m),
                readsLaterFilings
            )
            .Should()
            .HaveCount(dropped)
            .And.NotContain(AnchoredStandIn.FactKey.Of(sameLine));
    }

    // The statement drops what the fold drops, so a statement shows the figure the series shows.
    [Fact]
    public void ForStatement_DroppedFacts_LeaveTheStatement()
    {
        var december = new DateOnly(2025, 12, 31);
        var noteTotal = Balance(DebtCurrent, december, 10_918m);
        var faceLine = Balance(ShortTermBorrowings, december, 977m);
        var restamped = noteTotal.Restamped(2025, SecFiscalPeriod.FullYear);

        var statement = ShortTermDebt.ForStatement(
            [restamped, faceLine],
            2025,
            [faceLine],
            new HashSet<Guid>(),
            dropped: new HashSet<AnchoredStandIn.FactKey> { AnchoredStandIn.FactKey.Of(noteTotal) }
        );

        statement.Should().Equal(faceLine);
    }
}
