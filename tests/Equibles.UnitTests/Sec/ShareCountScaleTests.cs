using System.Globalization;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Share counts SEC filers tagged a thousand or a million times off, from the rows their filings left in the store on
/// 1 January 2027, some with a made-up filing beside them. Two proofs of different kinds correct one, a single proof
/// refuses it, and a right count beside a wrong filing stays as filed.
/// </summary>
public class ShareCountScaleTests
{
    private const string Basic = "WeightedAverageNumberOfSharesOutstandingBasic";
    private const string BasicEps = "EarningsPerShareBasic";
    private const string NetIncome = "NetIncomeLoss";
    private const string Repurchased = "StockRepurchasedDuringPeriodShares";
    private const string RepurchasedValue = "StockRepurchasedDuringPeriodValue";

    // Acadia's 10-Q for June 2025 and the one a year later that states the same six months again.
    private const string AcadiaThen = "0000950170-25-104295 2025-08-07";
    private const string AcadiaLater = "0001193125-26-333243 2026-08-05";
    private const string SixMonths = "2025-01-01 2025-06-30";

    private static List<ShareCountFigure> AcadiaAlone() =>
        [
            Figure(Basic, AcadiaThen, SixMonths, 167_321m, 0),
            Figure(BasicEps, AcadiaThen, SixMonths, 0.27m, 2, "USD/shares"),
            Figure(NetIncome, AcadiaThen, SixMonths, 45_653_000m, -3, "USD"),
            Figure(
                ShareCountScale.CoverCount,
                AcadiaThen,
                "2025-07-30 2025-07-30",
                168_712_220m,
                0
            ),
        ];

    private static List<ShareCountFigure> Acadia() =>
        [
            .. AcadiaAlone(),
            Figure(Basic, AcadiaLater, SixMonths, 167_321_000m, -3),
            Figure(BasicEps, AcadiaLater, SixMonths, 0.27m, 2, "USD/shares"),
            Figure(NetIncome, AcadiaLater, SixMonths, 45_653_000m, -3, "USD"),
        ];

    [Fact]
    public void Judge_EarningsAndALaterFilingGiveTheSameScale_CorrectsOnlyTheWrongCount()
    {
        var verdict = Judge(Acadia()).Should().ContainSingle().Subject;

        verdict.Count.Accession.Should().Be("0000950170-25-104295");
        verdict.Outcome.Should().Be(ShareCountScaleOutcome.ReadAtProvenScale);
        verdict.Factor.Should().Be(1_000m);
        verdict.Proven.Should().Be(167_321_000m);
        verdict
            .Proofs.Select(proof => proof.Kind)
            .Should()
            .BeEquivalentTo([
                ShareCountScaleProofKind.EarningsPerShare,
                ShareCountScaleProofKind.Comparative,
            ]);
        // Nobody could know it before the second filing.
        verdict.KnownFrom.Should().Be(new DateOnly(2026, 8, 5));
    }

    [Fact]
    public void Judge_OnlyTheCountsOwnEarningsContradictIt_RefusesIt()
    {
        var verdict = Judge(AcadiaAlone()).Should().ContainSingle().Subject;

        verdict.Outcome.Should().Be(ShareCountScaleOutcome.Refused);
        verdict.Proven.Should().BeNull();
        verdict.KnownFrom.Should().Be(new DateOnly(2025, 8, 7));
    }

    // The later filing repeats the mistake, so it proves nothing and neither copy is corrected.
    [Fact]
    public void Judge_BothFilingsRepeatTheMistake_RefusesBoth()
    {
        var figures = Acadia()
            .Select(figure =>
                figure.Tag == Basic ? figure with { Value = 167_321m, Decimals = 0 } : figure
            )
            .ToList();

        Judge(figures)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(verdict => verdict.Outcome == ShareCountScaleOutcome.Refused);
    }

    // Ashland's 10-Q for June 2026 tags 46 for the 46 million it prints; the filing of a year before tags them in full.
    [Fact]
    public void Judge_CountTaggedInMillions_IsReadAMillionTimesLarger()
    {
        const string then = "0000950170-25-100270 2025-07-30";
        const string later = "0001193125-26-324226 2026-07-29";
        const string quarter = "2025-04-01 2025-06-30";
        List<ShareCountFigure> figures =
        [
            Figure(Basic, then, quarter, 46_000_000m, -6),
            Figure(BasicEps, then, quarter, -16.21m, 2, "USD/shares"),
            Figure("ProfitLoss", then, quarter, -742_000_000m, -6, "USD"),
            Figure(Basic, later, quarter, 46m, 0),
            Figure(BasicEps, later, quarter, -16.21m, 2, "USD/shares"),
            Figure("ProfitLoss", later, quarter, -742_000_000m, -6, "USD"),
        ];

        var verdict = Judge(figures).Should().ContainSingle().Subject;

        verdict.Count.Value.Should().Be(46m);
        verdict.Proven.Should().Be(46_000_000m);
    }

    // The count is right and its filing's earnings are the figure a thousand times off: the cover page says so.
    [Fact]
    public void Judge_EarningsAreTheWrongFigure_LeavesTheCountAsFiled()
    {
        List<ShareCountFigure> figures =
        [
            Figure(Basic, AcadiaThen, SixMonths, 167_321_000m, -3),
            Figure(BasicEps, AcadiaThen, SixMonths, 0.27m, 2, "USD/shares"),
            Figure(NetIncome, AcadiaThen, SixMonths, 45_653m, 0, "USD"),
            Figure(
                ShareCountScale.CoverCount,
                AcadiaThen,
                "2025-07-30 2025-07-30",
                168_712_220m,
                0
            ),
        ];

        var verdict = Judge(figures).Should().ContainSingle().Subject;

        verdict.Outcome.Should().Be(ShareCountScaleOutcome.AsFiled);
        verdict.Reason.Should().Be(ShareCountScaleReason.GuardSpeaksForFiled);
    }

    // A filer of several classes has no one cover count, and its other filings tell which figure is wrong. The first case is
    // Endeavor's second quarter of 2021, whose count is right and whose income is in thousands; the second turns it round.
    // The quarter before is made up.
    [Theory]
    [InlineData(-319_597, 258_266_323, ShareCountScaleOutcome.AsFiled)]
    [InlineData(-319_597_000, 258_266_323_000, ShareCountScaleOutcome.Refused)]
    public void Judge_NoCoverCount_RefusesOnlyBesideEarningsOfTheUsualSize(
        decimal income,
        decimal count,
        ShareCountScaleOutcome expected
    )
    {
        const string quarter = "2021-04-01 2021-06-30";
        const string now = "0001766363-21-000020 2021-09-01";
        const string before = "0001766363-21-000010 2021-06-02";
        const string firstQuarter = "2021-01-01 2021-03-31";
        List<ShareCountFigure> figures =
        [
            Figure(Basic, now, quarter, count),
            Figure(BasicEps, now, quarter, -1.24m, 2, "USD/shares"),
            Figure(NetIncome, now, quarter, income, null, "USD"),
            Figure(BasicEps, before, firstQuarter, 0.05m, 2, "USD/shares"),
            Figure(NetIncome, before, firstQuarter, 62_000_000m, null, "USD"),
        ];

        Judge(figures).Should().ContainSingle().Which.Outcome.Should().Be(expected);
    }

    // A shell of two billion shares that loses fourteen thousand dollars prints (0.01) for far less.
    [Fact]
    public void Judge_LossPrintedAsTheSmallestCent_ProvesNoCountTooLarge()
    {
        const string filing = "0001599916-22-000311 2022-11-14";
        const string quarter = "2021-07-01 2021-09-30";
        List<ShareCountFigure> figures =
        [
            Figure(Basic, filing, quarter, 2_315_276_582m),
            Figure(BasicEps, filing, quarter, -0.01m, 2, "USD/shares"),
            Figure(NetIncome, filing, quarter, -14_192m, 0, "USD"),
        ];

        Judge(figures).Should().BeEmpty();
    }

    // First Community's 10-Q for September 2025 tags its table of earnings per share in thousands, income included, and the
    // full income on the face of the statement. Its cover page says which one goes with the count.
    [Fact]
    public void Judge_FilingsOwnTableIsAllInThousands_StillRefusesTheCount()
    {
        const string filing = "0001552781-25-000402 2025-11-07";
        const string quarter = "2025-07-01 2025-09-30";
        List<ShareCountFigure> figures =
        [
            Figure(Basic, filing, quarter, 7_668m),
            Figure(BasicEps, filing, quarter, 0.68m, null, "USD/shares"),
            Figure(
                "NetIncomeLossAvailableToCommonStockholdersBasic",
                filing,
                quarter,
                5_192m,
                0,
                "USD"
            ),
            Figure(NetIncome, filing, quarter, 5_192_000m, -3, "USD"),
            Figure(ShareCountScale.CoverCount, filing, "2025-11-07 2025-11-07", 7_689_694m),
        ];

        var verdict = Judge(figures).Should().ContainSingle().Subject;

        verdict.Outcome.Should().Be(ShareCountScaleOutcome.Refused);
        verdict.Factor.Should().Be(1_000m);
    }

    // One filing that misstates both its count and its earnings would prove the right filing wrong by itself.
    [Fact]
    public void Judge_BothProofsComeFromOneFiling_DoesNotCorrect()
    {
        List<ShareCountFigure> figures =
        [
            Figure(Basic, AcadiaThen, SixMonths, 167_321_000m, -3),
            Figure(Basic, AcadiaLater, SixMonths, 167_321m, 0),
            Figure(BasicEps, AcadiaLater, SixMonths, 0.27m, 2, "USD/shares"),
            Figure(NetIncome, AcadiaLater, SixMonths, 45_653m, 0, "USD"),
        ];

        Judge(figures)
            .Should()
            .ContainSingle()
            .Which.Reason.Should()
            .Be(ShareCountScaleReason.Undecided);
    }

    // Shares consolidated a thousand to one, by one split or by two, between the filings that state the period.
    [Theory]
    [InlineData("0.001")]
    [InlineData("0.02,0.05")]
    public void Judge_RecordedSplitsExplainTheGap_LeavesTheCountAsFiled(string ratios)
    {
        var splits = ratios
            .Split(',')
            .Select((ratio, i) => new ShareCountSplit(new DateOnly(2026, 1 + i, 15), Number(ratio)))
            .ToList();

        var verdict = Judge(Acadia(), splits).Should().ContainSingle().Subject;

        verdict.Outcome.Should().Be(ShareCountScaleOutcome.AsFiled);
        verdict.Reason.Should().Be(ShareCountScaleReason.RecordedSplit);
    }

    [Fact]
    public void Judge_SplitLongBeforeThePeriod_ExplainsNothing() =>
        Judge(Acadia(), [new ShareCountSplit(new DateOnly(2019, 3, 1), 0.001m)])
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(ShareCountScaleOutcome.ReadAtProvenScale);

    // A hundred times off is no scale: cents and percentages produce it on right figures.
    [Fact]
    public void Judge_CountAHundredTimesOff_HasNoVerdict()
    {
        var figures = Acadia()
            .Select(figure =>
                figure.Tag == Basic && figure.Value == 167_321m
                    ? figure with
                    {
                        Value = 1_673_210m,
                    }
                    : figure
            )
            .ToList();

        Judge(figures).Should().BeEmpty();
    }

    // Basic and diluted counts of one period are two figures: one never proves the other.
    [Fact]
    public void Judge_OnlyTheOtherBasisDisagrees_HasNoVerdict()
    {
        List<ShareCountFigure> figures =
        [
            Figure(Basic, AcadiaThen, SixMonths, 167_321m, 0),
            Figure(
                "WeightedAverageNumberOfDilutedSharesOutstanding",
                AcadiaLater,
                SixMonths,
                167_321_000m,
                -3
            ),
        ];

        Judge(figures).Should().BeEmpty();
    }

    // Green Brick's 10-Q for September 2026: the year to date less the half-year leaves 264,215.
    private static List<ShareCountFigure> GreenBrick() =>
        [
            Figure(Repurchased, GreenBrickHalf, "2026-01-01 2026-06-30", 256_875m, 0),
            Figure(Repurchased, GreenBrickThird, "2026-01-01 2026-09-30", 521_090m, 0),
            Figure(Repurchased, GreenBrickThird, ThirdQuarter, 264_215_000m, 0),
            Figure(RepurchasedValue, GreenBrickThird, ThirdQuarter, 18_095_000m, -3, "USD"),
        ];

    private const string GreenBrickHalf = "0001628280-26-050640 2026-07-29";
    private const string GreenBrickThird = "0001628280-26-067949 2026-10-28";
    private const string ThirdQuarter = "2026-07-01 2026-09-30";

    [Fact]
    public void Judge_ComponentsAndThePriceContradictARepurchase_RefusesIt()
    {
        var verdict = Judge(GreenBrick(), close: 68m).Should().ContainSingle().Subject;

        verdict.Count.Value.Should().Be(264_215_000m);
        verdict.Family.Should().Be(ShareCountFamily.Repurchased);
        verdict.Outcome.Should().Be(ShareCountScaleOutcome.Refused);
        verdict.Guard.Says.Should().Be(ShareCountScaleGuard.SpeaksForProven);
    }

    // Without a price the year to date could as well be the wrong side.
    [Fact]
    public void Judge_ComponentsAloneContradictARepurchase_LeavesItAsFiled() =>
        Judge(GreenBrick())
            .Should()
            .ContainSingle()
            .Which.Reason.Should()
            .Be(ShareCountScaleReason.Undecided);

    [Fact]
    public void Judge_ComponentsAndALaterFilingAgreeOnARepurchase_CorrectsIt()
    {
        const string yearLater = "0001628280-27-070000 2027-10-27";
        List<ShareCountFigure> figures =
        [
            .. GreenBrick(),
            Figure(Repurchased, yearLater, ThirdQuarter, 264_215m, 0),
        ];

        var verdicts = Judge(figures, close: 68m);

        // The later filing is contradicted as well, and the price speaks for it.
        verdicts
            .Single(other => other.Count.Value == 264_215m)
            .Outcome.Should()
            .Be(ShareCountScaleOutcome.AsFiled);
        var verdict = verdicts.Single(other => other.Count.Value == 264_215_000m);
        verdict.Proven.Should().Be(264_215m);
        verdict.KnownFrom.Should().Be(new DateOnly(2027, 10, 27));
    }

    // The price is a guard: it stops a correction two proofs agree on.
    [Fact]
    public void Judge_PricePaidSpeaksForTheFiledRepurchase_LeavesItAsFiled()
    {
        List<ShareCountFigure> figures =
        [
            .. GreenBrick(),
            Figure(Repurchased, "0001628280-27-070000 2027-10-27", ThirdQuarter, 264_215m, 0),
        ];

        Judge(figures, close: 0.068m)
            .Single(verdict => verdict.Count.Value == 264_215_000m)
            .Reason.Should()
            .Be(ShareCountScaleReason.GuardSpeaksForFiled);
    }

    // American National Bankshares' 2023 filings restate 2022's repurchases a thousand times too large, all periods
    // alike, so the wrong counts add up among themselves and against the right ones.
    private static List<ShareCountFigure> AmericanNational()
    {
        const string half = "0001437749-22-019057 2022-08-05";
        const string third = "0001437749-22-026314 2022-11-08";
        const string halfAgain = "0001437749-23-022771 2023-08-09";
        const string thirdAgain = "0001437749-23-030872 2023-11-08";
        const string sixMonths = "2022-01-01 2022-06-30";
        const string nineMonths = "2022-01-01 2022-09-30";
        const string quarter = "2022-07-01 2022-09-30";
        return
        [
            Figure(Repurchased, half, sixMonths, 143_605m),
            Figure(Repurchased, third, nineMonths, 203_709m),
            Figure(Repurchased, third, quarter, 60_104m),
            Figure(Repurchased, halfAgain, sixMonths, 143_605_000m),
            Figure(Repurchased, thirdAgain, nineMonths, 203_709_000m),
            Figure(Repurchased, thirdAgain, quarter, 60_104_000m),
            Figure(RepurchasedValue, half, sixMonths, 5_327_000m, null, "USD"),
            Figure(RepurchasedValue, third, nineMonths, 7_386_000m, null, "USD"),
            Figure(RepurchasedValue, third, quarter, 2_059_000m, null, "USD"),
            Figure(RepurchasedValue, halfAgain, sixMonths, 5_327_000m, null, "USD"),
            Figure(RepurchasedValue, thirdAgain, nineMonths, 7_386_000m, null, "USD"),
            Figure(RepurchasedValue, thirdAgain, quarter, 2_059_000m, null, "USD"),
        ];
    }

    // The wrong counts add up among themselves too, which says nothing: the price speaks against each of them. The half-year
    // is proven by its own filing of 2022 and by the two figures of the next one. The other two periods have that next
    // filing on both sides, which is one witness, so they wait.
    [Fact]
    public void Judge_FilerRestatesEveryPeriodAtTheWrongScale_TouchesOnlyTheWrongFilings()
    {
        var verdicts = Judge(AmericanNational(), close: 35m);

        verdicts
            .Where(verdict => verdict.Count.Filed.Year == 2023)
            .Select(verdict => (verdict.Count.Value, verdict.Outcome, verdict.Proven))
            .Should()
            .BeEquivalentTo([
                (143_605_000m, ShareCountScaleOutcome.ReadAtProvenScale, (decimal?)143_605m),
                (203_709_000m, ShareCountScaleOutcome.Refused, null),
                (60_104_000m, ShareCountScaleOutcome.Refused, null),
            ]);
        verdicts
            .Where(verdict => verdict.Count.Filed.Year == 2022)
            .Should()
            .OnlyContain(verdict => verdict.Outcome == ShareCountScaleOutcome.AsFiled);
    }

    // ATN's filings of August and November 2024 state 2023's repurchases a thousand times too large, one after the other, so
    // nine months less a quarter still leave the half-year. A component supports it only by a price of its own: in the
    // second case the nine months cost what 359 million shares would.
    [Theory]
    [InlineData(13_152_000, ShareCountScaleOutcome.ReadAtProvenScale)]
    [InlineData(13_152_000_000, ShareCountScaleOutcome.Refused)]
    public void Judge_ConsecutiveFilingsMistaggedAlike_SupportEachOtherOnlyByAPrice(
        decimal costOfNineMonths,
        ShareCountScaleOutcome expected
    )
    {
        const string bought = "TreasuryStockSharesAcquired";
        const string cost = "TreasuryStockValueAcquiredCostMethod";
        const string half = "0001558370-23-014191 2023-08-09";
        const string third = "0001558370-23-018245 2023-11-08";
        const string halfAgain = "0001558370-24-011708 2024-08-09";
        const string thirdAgain = "0001558370-24-015284 2024-11-12";
        const string sixMonths = "2023-01-01 2023-06-30";
        const string nineMonths = "2023-01-01 2023-09-30";
        const string quarter = "2023-07-01 2023-09-30";
        const int exact = int.MaxValue;
        List<ShareCountFigure> figures =
        [
            Figure(bought, half, sixMonths, 217_697m, exact),
            Figure(bought, third, nineMonths, 359_620m, exact),
            Figure(bought, third, quarter, 141_923m, exact),
            Figure(bought, halfAgain, sixMonths, 217_697_000m, -3),
            Figure(cost, halfAgain, sixMonths, 8_261_000m, -3, "USD"),
            Figure(bought, thirdAgain, nineMonths, 359_620_000m, -3),
            Figure(cost, thirdAgain, nineMonths, costOfNineMonths, -3, "USD"),
            Figure(bought, thirdAgain, quarter, 141_923_000m, -3),
            Figure(cost, thirdAgain, quarter, 4_891_000m, -3, "USD"),
        ];

        var verdict = Judge(figures, close: 40.05m)
            .Single(verdict => verdict.Count.Value == 217_697_000m);

        verdict.Outcome.Should().Be(expected);
        if (expected == ShareCountScaleOutcome.Refused)
        {
            verdict.Reason.Should().Be(ShareCountScaleReason.FiledValueSupported);
            verdict.ForFiled.Should().ContainSingle().Which.Value.Should().Be(359_620_000m);
            verdict
                .SupportingPrices.Should()
                .ContainSingle()
                .Which.Figures.Should()
                .ContainSingle(figure => figure.Value == costOfNineMonths);
            verdict.AddingUp.Should().HaveCount(2);
        }
        else
            // Since the first of the two filings: the second changed nothing.
            verdict.KnownFrom.Should().Be(new DateOnly(2024, 8, 9));
    }

    // Parks! America's 10-Q for March 2025 restates for the reverse and forward split of the day after April, of which the
    // 1 for 500 is recorded. Its count could be on the old shares, so neither proof settles it. The cover page of December
    // counts the old shares and has no say: a small split in its place leaves the two proofs alone, and without one it
    // speaks for the count.
    [Theory]
    [InlineData("0.002", ShareCountScaleOutcome.Refused, ShareCountScaleReason.RecordedSplit)]
    [InlineData("0.5", ShareCountScaleOutcome.ReadAtProvenScale, ShareCountScaleReason.TwoProofs)]
    [InlineData(null, ShareCountScaleOutcome.Refused, ShareCountScaleReason.FiledValueSupported)]
    public void Judge_SplitBetweenThePeriodAndItsFiling_LeavesOpenOnlyWhatItCouldExplain(
        string ratio,
        ShareCountScaleOutcome expected,
        ShareCountScaleReason reason
    )
    {
        const string annual = "0001493152-24-049988 2024-12-13";
        const string then = "0001641172-25-009444 2025-05-09";
        const string later = "0001493152-26-022265 2026-05-11";
        const string quarter = "2024-12-30 2025-03-30";
        const int exact = int.MaxValue;
        List<ShareCountFigure> figures =
        [
            Figure(ShareCountScale.CoverCount, annual, "2024-12-09 2024-12-09", 75_726_851m, exact),
            Figure(Basic, then, quarter, 757_270_000m, -3),
            Figure(BasicEps, then, quarter, -0.33m, exact, "USD/shares"),
            Figure(NetIncome, then, quarter, -247_762m, 0, "USD"),
            Figure(ShareCountScale.CoverCount, then, "2025-05-07 2025-05-07", 753_607m, exact),
            Figure(Basic, later, quarter, 757_270m, exact),
            Figure(BasicEps, later, quarter, -0.33m, exact, "USD/shares"),
            Figure(NetIncome, later, quarter, -247_762m, 0, "USD"),
        ];
        List<ShareCountSplit> splits =
            ratio == null ? [] : [new ShareCountSplit(Day("2025-05-01"), Number(ratio))];

        var verdict = Judge(figures, splits).Single(verdict => verdict.Count.Value == 757_270_000m);

        verdict.Outcome.Should().Be(expected);
        verdict.Reason.Should().Be(reason);
        verdict.ForFiled.Should().HaveCount(ratio == null ? 1 : 0);
    }

    // The nearest cover page counts the shares of before a split and the count those of after it: it guards nothing either.
    [Theory]
    [InlineData("2025-07-15", ShareCountScaleReason.Undecided)]
    [InlineData("2025-04-15", ShareCountScaleReason.OneProof)]
    public void Judge_OnlyCoverCountLiesAcrossASplit_IsNoGuard(
        string effective,
        ShareCountScaleReason expected
    )
    {
        List<ShareCountFigure> figures =
        [
            .. AcadiaAlone().Where(figure => figure.Tag != ShareCountScale.CoverCount),
            FirstQuarterCover(),
        ];

        Judge(figures, [new ShareCountSplit(Day(effective), 2m)])
            .Should()
            .ContainSingle()
            .Which.Reason.Should()
            .Be(expected);
    }

    [Fact]
    public void Judge_FilerRestatesEveryPeriodAndNoPriceIsKnown_TouchesNothing() =>
        Judge(AmericanNational())
            .Should()
            .OnlyContain(verdict => verdict.Outcome == ShareCountScaleOutcome.AsFiled);

    // Acadia's cover pages around the six months, each from a filing read with its dimensions.
    private const string AcadiaFirstQuarter = "0000950170-25-066231 2025-05-08";

    private static ShareCountFigure FirstQuarterCover(decimal value = 167_361_851m) =>
        Figure(ShareCountScale.CoverCount, AcadiaFirstQuarter, "2025-04-30 2025-04-30", value, 0);

    private static List<ShareCountFiling> Read(params string[] filings) =>
        [.. filings.Select(filing => Filing(filing, isRead: true))];

    private static ShareCountFiling Filing(
        string filing,
        bool isRead,
        bool statesClasses = false
    ) => new(filing.Split(' ')[0], Day(filing.Split(' ')[1]), isRead, statesClasses);

    [Fact]
    public void Judge_AnotherFilingsCoverCountBesideTheCountsOwnEarnings_CorrectsIt()
    {
        List<ShareCountFigure> figures = [.. AcadiaAlone(), FirstQuarterCover()];

        var verdict = Judge(figures, filings: Read(AcadiaThen, AcadiaFirstQuarter))
            .Should()
            .ContainSingle()
            .Subject;

        verdict.Proven.Should().Be(167_321_000m);
        verdict.KnownFrom.Should().Be(new DateOnly(2025, 8, 7));
        var cover = verdict.Proofs[0];
        cover.Kind.Should().Be(ShareCountScaleProofKind.CoverCount);
        cover.Figures.Should().ContainSingle().Which.Value.Should().Be(167_361_851m);
        // The count's own cover page had to agree, and proves nothing by itself.
        cover.Checked.Should().ContainSingle().Which.Value.Should().Be(168_712_220m);
    }

    public static TheoryData<string> WeakCovers =>
        ["own filing only", "unread", "class stated", "too far", "moving", "split", "two counts"];

    [Theory]
    [MemberData(nameof(WeakCovers))]
    public void Judge_CoverCountThatProvesNothing_LeavesTheRefusal(string weakness)
    {
        var figures = AcadiaAlone();
        var filings = Read(AcadiaThen, AcadiaFirstQuarter);
        List<ShareCountSplit> splits = [];
        switch (weakness)
        {
            case "unread":
                figures.Add(FirstQuarterCover());
                filings = Read(AcadiaThen);
                break;
            case "class stated":
                figures.Add(FirstQuarterCover());
                filings.Add(
                    Filing("0000950170-25-090000 2025-06-20", isRead: true, statesClasses: true)
                );
                break;
            case "too far":
                const string older = "0000950170-24-122513 2024-11-07";
                figures.Add(
                    Figure(ShareCountScale.CoverCount, older, "2024-10-29 2024-10-29", 166_391_891m)
                );
                filings.AddRange(Read(older));
                break;
            case "moving":
                // Within twice the proposal, and the two covers more than twice apart.
                figures.Add(FirstQuarterCover(84_000_000m));
                break;
            case "split":
                figures.Add(FirstQuarterCover());
                splits = [new ShareCountSplit(new DateOnly(2025, 1, 15), 2m)];
                break;
            case "two counts":
                figures.Add(FirstQuarterCover());
                figures.Add(FirstQuarterCover(167_000_000m));
                break;
        }

        Judge(figures, splits, filings: filings)
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(ShareCountScaleOutcome.Refused);
    }

    // Tofutti's 10-Q for September 2023 with the one it follows, which tags its common holders' loss in thousands as it does
    // the count. Every figure of the later filing and a cover page of a third speak against the count, and still a pair of
    // figures supports it: it is refused, never corrected.
    [Fact]
    public void Judge_AnotherFilingsEarningsSupportTheFiledCount_RefusesInsteadOfCorrecting()
    {
        const string before = "0001493152-22-032507 2022-11-15";
        const string later = "0001493152-23-041071 2023-11-14";
        const string cover = "0001493152-22-023189 2022-08-16";
        const string nineMonths = "2022-01-02 2022-10-01";
        const string toCommon = "NetIncomeLossAvailableToCommonStockholdersBasic";
        const int exact = int.MaxValue;
        List<ShareCountFigure> figures =
        [
            Figure(Basic, before, nineMonths, 5_154m, exact),
            Figure(BasicEps, before, nineMonths, -0.04m, exact, "USD/shares"),
            Figure(NetIncome, before, nineMonths, -195_000m, -3, "USD"),
            Figure(toCommon, before, nineMonths, -195m, 0, "USD"),
            Figure(Basic, later, nineMonths, 5_154m, exact),
            Figure(BasicEps, later, nineMonths, -0.04m, exact, "USD/shares"),
            Figure(NetIncome, later, nineMonths, -195_000m, -3, "USD"),
            Figure(toCommon, later, nineMonths, -195_000m, -3, "USD"),
            Figure(ShareCountScale.CoverCount, cover, "2022-08-16 2022-08-16", 5_153_706m, exact),
            Figure(ShareCountScale.CoverCount, before, "2022-11-15 2022-11-15", 5_153_706m, exact),
            Figure(ShareCountScale.CoverCount, later, "2023-11-14 2023-11-14", 5_153_706m, exact),
        ];

        var verdict = Judge(figures, filings: Read(before, later, cover))
            .Single(verdict => verdict.Count.Accession == "0001493152-23-041071");

        verdict.Outcome.Should().Be(ShareCountScaleOutcome.Refused);
        verdict.Reason.Should().Be(ShareCountScaleReason.FiledValueSupported);
        verdict.Proofs.Should().HaveCount(2);
        verdict
            .ForFiled.Select(figure => (figure.Tag, figure.Value, figure.Accession))
            .Should()
            .BeEquivalentTo([
                (toCommon, -195m, "0001493152-22-032507"),
                (BasicEps, -0.04m, "0001493152-22-032507"),
            ]);
    }

    // Data I/O's 10-Q for March 2022 states its loss in full and again in thousands beside a count in thousands. A later
    // filing and the full loss prove the scale, and the loss in thousands supports the count.
    [Fact]
    public void Judge_TheCountsOwnFilingSupportsItToo_RefusesInsteadOfCorrectingFromALaterFiling()
    {
        const string then = "0001654954-22-006563 2022-05-12";
        const string later = "0001654954-23-006550 2023-05-15";
        const string quarter = "2022-01-01 2022-03-31";
        List<ShareCountFigure> figures =
        [
            Figure(Basic, then, quarter, 8_622m, 0),
            Figure(BasicEps, then, quarter, -0.21m, int.MaxValue, "USD/shares"),
            Figure(NetIncome, then, quarter, -1_820_000m, -3, "USD"),
            Figure("ProfitLoss", then, quarter, -1_820m, 0, "USD"),
            Figure(ShareCountScale.CoverCount, then, "2022-04-30 2022-04-30", 8_624_171m, 0),
            Figure(Basic, later, quarter, 8_622_000m, -3),
            Figure(BasicEps, later, quarter, -0.21m, int.MaxValue, "USD/shares"),
            Figure(NetIncome, later, quarter, -1_820_000m, -3, "USD"),
        ];

        var verdict = Judge(figures).Should().ContainSingle().Subject;

        verdict.Count.Value.Should().Be(8_622m);
        verdict.Outcome.Should().Be(ShareCountScaleOutcome.Refused);
        verdict.Reason.Should().Be(ShareCountScaleReason.FiledValueSupported);
    }

    // AAR's 10-Q for February 2025 states 35.2 to one place. With 14.0 million of income to the nearest hundred thousand
    // and 0.39 a share, no count that rounds to 35.2 million fits: 35.25 million shares at 0.395 stay below 13.95 million.
    [Fact]
    public void Judge_TheStatedPrecisionRulesTheEarningsOut_TheyProveNothing()
    {
        const string then = "0001104659-24-037408 2024-03-21";
        const string later = "0001410578-25-000519 2025-03-28";
        const string quarter = "2023-12-01 2024-02-29";
        List<ShareCountFigure> figures =
        [
            Figure(Basic, then, quarter, 35_200_000m, -5),
            Figure(Basic, later, quarter, 35.2m, 1),
            Figure(BasicEps, later, quarter, 0.39m, 2, "USD/shares"),
            Figure(NetIncome, later, quarter, 14_000_000m, -5, "USD"),
            Figure(ShareCountScale.CoverCount, later, "2025-02-28 2025-02-28", 36_103_802m),
        ];

        var verdict = Judge(figures).Single(verdict => verdict.Count.Value == 35.2m);

        verdict.Outcome.Should().Be(ShareCountScaleOutcome.Refused);
        verdict.Proofs.Should().ContainSingle();
    }

    // CompX's 10-Q for September 2026 tags 1.5 to three places for basic earnings and to two for diluted, beside one count.
    // 18,471,000 over 12,330,000 is 1.498: within a cent's rounding and not within a tenth of one.
    [Theory]
    [InlineData(3, false)]
    [InlineData(2, true)]
    public void Judge_EarningsPerShareStatedFinerThanTheyFit_ProveNothing(int decimals, bool fits)
    {
        const string filing = "0001104659-26-122705 2026-11-04";
        const string nineMonths = "2026-01-01 2026-09-30";
        List<ShareCountFigure> figures =
        [
            Figure(Basic, filing, nineMonths, 12_330m, 0),
            Figure(BasicEps, filing, nineMonths, 1.5m, decimals, "USD/shares"),
            Figure(NetIncome, filing, nineMonths, 18_471_000m, -3, "USD"),
        ];

        Judge(figures).Should().HaveCount(fits ? 1 : 0);
    }

    // 10,000 stated to the share is no 10.4 million rounded. Only without a precision may its zeros be rounding.
    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(int.MaxValue, false)]
    [InlineData(null, true)]
    public void Judge_RoundCountWithAPrecision_IsExactToIt(int? decimals, bool fits)
    {
        List<ShareCountFigure> figures =
        [
            Figure(Basic, AcadiaThen, SixMonths, 10_000m, decimals),
            Figure(BasicEps, AcadiaThen, SixMonths, 1m, 2, "USD/shares"),
            Figure(NetIncome, AcadiaThen, SixMonths, 10_400_123m, 0, "USD"),
            FirstQuarterCover(10_400_000m),
        ];

        var verdicts = Judge(figures, filings: Read(AcadiaThen, AcadiaFirstQuarter));

        verdicts
            .Any(verdict => verdict.Outcome == ShareCountScaleOutcome.ReadAtProvenScale)
            .Should()
            .Be(fits);
    }

    // A cover page count is of one day. One tagged with a span proves nothing, guards nothing and disturbs nothing.
    [Theory]
    [InlineData("2025-01-01 2025-04-30")]
    [InlineData("2025-04-30 2025-04-30")]
    public void Judge_CoverCountTaggedWithASpan_IsNoCoverCount(string span)
    {
        List<ShareCountFigure> figures =
        [
            .. AcadiaAlone(),
            Figure(ShareCountScale.CoverCount, AcadiaFirstQuarter, span, 167_361_851m, 0) with
            {
                PeriodType = FactPeriodType.Duration,
            },
        ];

        var verdict = Judge(figures, filings: Read(AcadiaThen, AcadiaFirstQuarter))
            .Should()
            .ContainSingle()
            .Subject;

        verdict.Outcome.Should().Be(ShareCountScaleOutcome.Refused);
        verdict.Guard.Figures.Should().OnlyContain(figure => figure.IsInstant);

        // Alone, it does not even speak against the count.
        figures.RemoveAll(figure => figure.Tag == ShareCountScale.CoverCount && figure.IsInstant);
        Judge(figures)
            .Should()
            .ContainSingle()
            .Which.Reason.Should()
            .Be(ShareCountScaleReason.Undecided);
    }

    // An amendment states its cover again, later: it is no second original.
    [Fact]
    public void Judge_CoverCountOfAnAmendment_ProvesNothing()
    {
        List<ShareCountFigure> figures =
        [
            .. AcadiaAlone(),
            FirstQuarterCover() with
            {
                IsAmendment = true,
            },
        ];

        Judge(figures, filings: Read(AcadiaThen, AcadiaFirstQuarter))
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(ShareCountScaleOutcome.Refused);
    }

    // Green Brick's close of 68 dollars, with a consolidation of a thousand to one after the filing. While the stored closes
    // wait for it they stay as they are; once they carry it the same day reads 68,000, and the filing's share cost 68.
    [Theory]
    [InlineData(false, 68)]
    [InlineData(true, 68_000)]
    public void Judge_SplitAfterTheFiling_LeavesThePastCloseWhereItWas(bool inPrices, int stored)
    {
        var verdict = Judge(
                GreenBrick(),
                [new ShareCountSplit(new DateOnly(2027, 1, 20), 0.001m, inPrices)],
                close: stored
            )
            .Should()
            .ContainSingle()
            .Subject;

        verdict.Outcome.Should().Be(ShareCountScaleOutcome.Refused);
        verdict.Guard.Close.Should().Be(68m);
        verdict.Guard.StoredClose.Should().Be(stored);
        verdict.Guard.TakenOut.Should().HaveCount(inPrices ? 1 : 0);
    }

    // A 10-Q drawn up days before a consolidation of a thousand to one can state the new shares already, and then its count
    // is right beside the older filing's. Half a year before it nothing could.
    [Theory]
    [InlineData("2025-09-20", ShareCountScaleReason.RecordedSplit)]
    [InlineData("2026-03-20", ShareCountScaleReason.TwoProofs)]
    public void Judge_ConsolidationAfterTheFilings_ExplainsOnlyWhatCouldStateIt(
        string effective,
        ShareCountScaleReason expected
    )
    {
        List<ShareCountFigure> figures =
        [
            .. AcadiaAlone(),
            Figure(Basic, "0000950170-25-100000 2025-07-30", SixMonths, 167_321_000m, -3),
        ];

        Judge(figures, [new ShareCountSplit(Day(effective), 0.001m)])
            .Single(verdict => verdict.Count.Value == 167_321m)
            .Reason.Should()
            .Be(expected);
    }

    // The usual income is the middle one of 1, 1.2 and 100 million, and 101 million filed later makes it 100. Each verdict
    // keeps all it chose from, so the change reads from the two of them.
    [Fact]
    public void Judge_ALaterFigureMovesTheUsualOne_EachVerdictKeepsWhatItWasChosenFrom()
    {
        const string earlier = "0001766363-25-000010 2025-05-08";
        const string later = "0001766363-25-000030 2025-11-06";
        const string quarter = "2024-01-01 2024-03-31";
        List<ShareCountFigure> figures =
        [
            .. AcadiaAlone().Where(figure => figure.Tag is Basic or BasicEps),
            Figure(NetIncome, AcadiaThen, SixMonths, 45_653_000m, -3, "USD"),
            Figure(BasicEps, earlier, quarter, 0.25m, 2, "USD/shares"),
            Figure(NetIncome, earlier, quarter, 1_000_000m, -3, "USD"),
            Figure(NetIncome, earlier, "2023-01-01 2023-03-31", 1_200_000m, -3, "USD"),
            Figure(NetIncome, earlier, "2023-04-01 2023-06-30", 100_000_000m, -3, "USD"),
            Figure(NetIncome, later, "2023-07-01 2023-09-30", 101_000_000m, -3, "USD"),
        ];

        var history = ShareCountScale
            .Judge(new ShareCountEvidence(figures, []))
            .OrderBy(verdict => verdict.KnownFrom)
            .ToList();

        history
            .Select(verdict => (verdict.Outcome, verdict.KnownFrom))
            .Should()
            .Equal(
                (ShareCountScaleOutcome.AsFiled, new DateOnly(2025, 8, 7)),
                (ShareCountScaleOutcome.Refused, new DateOnly(2025, 11, 6))
            );
        decimal[] Incomes(ShareCountScaleVerdict verdict) =>
            [
                .. verdict
                    .Guard.ChosenFrom.Where(figure => figure.Tag == NetIncome)
                    .Select(figure => figure.Value),
            ];
        Incomes(history[0]).Should().Equal(1_000_000m, 1_200_000m, 100_000_000m);
        Incomes(history[1]).Should().Equal(1_000_000m, 1_200_000m, 100_000_000m, 101_000_000m);
        history[0]
            .Guard.ChosenFrom.Should()
            .OnlyContain(figure => figure.Filed.Year == 2025 && figure.Filed.Month == 5);
    }

    // Visium's amended report restated its count for a split and an earlier report's earnings did not: with a third
    // filing's cover, both would stand on the old shares against the right count.
    [Fact]
    public void Judge_EarningsOfAnotherFilingBesideACoverCount_DoNotCorrect()
    {
        const string earlier = "0000950170-25-100000 2025-07-30";
        var figures = AcadiaAlone()
            .Where(figure => figure.Tag == Basic)
            .Append(Figure(BasicEps, earlier, SixMonths, 0.27m, 2, "USD/shares"))
            .Append(Figure(NetIncome, earlier, SixMonths, 45_653_000m, -3, "USD"))
            .Append(FirstQuarterCover())
            .ToList();

        Judge(figures, filings: Read(AcadiaThen, earlier, AcadiaFirstQuarter))
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(ShareCountScaleOutcome.Refused);
    }

    // Until a cover page arrived nothing told which side was wrong, and no view of those months may say otherwise.
    [Fact]
    public void Judge_TheOnlyCoverCountIsFiledLater_IsNotKnownBefore()
    {
        const string next = "0001193125-25-267453 2025-11-06";
        var figures = AcadiaAlone()
            .Where(figure => figure.Tag != ShareCountScale.CoverCount)
            .Append(Figure(ShareCountScale.CoverCount, next, "2025-10-29 2025-10-29", 169_181_817m))
            .ToList();

        var history = ShareCountScale.Judge(new ShareCountEvidence(figures, []));

        history
            .OrderBy(verdict => verdict.KnownFrom)
            .Select(verdict => (verdict.Outcome, verdict.KnownFrom, verdict.KnownUntil))
            .Should()
            .Equal(
                (
                    ShareCountScaleOutcome.AsFiled,
                    new DateOnly(2025, 8, 7),
                    (DateOnly?)new DateOnly(2025, 11, 6)
                ),
                (ShareCountScaleOutcome.Refused, new DateOnly(2025, 11, 6), null)
            );
    }

    // On every filing day the whole record says what it said when the later filings had not come yet.
    [Theory]
    [InlineData("Acadia")]
    [InlineData("American National")]
    [InlineData("Green Brick")]
    public void Judge_LaterFilingsWithheld_GivesTheVerdictsOfThatDay(string filer)
    {
        List<ShareCountFigure> figures = filer switch
        {
            "Acadia" =>
            [
                .. Acadia(),
                Figure(
                    ShareCountScale.CoverCount,
                    "0001193125-25-267453 2025-11-06",
                    "2025-10-29 2025-10-29",
                    169_181_817m
                ),
            ],
            "American National" => AmericanNational(),
            _ =>
            [
                .. GreenBrick(),
                Figure(Repurchased, "0001628280-27-070000 2027-10-27", ThirdQuarter, 264_215m),
            ],
        };
        decimal? close =
            filer == "Acadia" ? null
            : filer == "Green Brick" ? 68m
            : 35m;
        // A consolidation that every later close carries, and one that is announced and no close carries yet.
        var carried = new ShareCountSplit(
            filer switch
            {
                "Acadia" => new DateOnly(2026, 9, 1),
                "American National" => new DateOnly(2023, 9, 1),
                _ => new DateOnly(2027, 1, 20),
            },
            0.001m,
            InPrices: true
        );
        var announced = new ShareCountSplit(new DateOnly(2028, 1, 3), 0.001m);
        List<ShareCountSplit> splits = [carried, announced];
        var filings = figures
            .Select(figure => new ShareCountFiling(figure.Accession, figure.Filed, true, false))
            .Distinct()
            .ToList();
        var history = ShareCountScale.Judge(
            new ShareCountEvidence(figures, splits, filings, (_, _) => close / carried.Ratio)
        );

        var days = figures
            .Select(figure => figure.Filed)
            .Concat(splits.Select(split => split.Effective))
            .Distinct();
        foreach (var day in days)
        {
            var then = ShareCountScale.Judge(
                new ShareCountEvidence(
                    [.. figures.Where(figure => figure.Filed <= day)],
                    [.. splits.Where(split => split.Effective <= day)],
                    [.. filings.Where(filing => filing.Filed <= day)],
                    (_, _) => day < carried.Effective ? close : close / carried.Ratio
                )
            );
            history
                .Where(verdict =>
                    verdict.KnownFrom <= day
                    && (verdict.KnownUntil == null || day < verdict.KnownUntil)
                )
                .Select(verdict => verdict with { KnownUntil = null })
                .Should()
                // The stored close moves with the split and the filing's close does not.
                .BeEquivalentTo(
                    then.Where(verdict => verdict.Stands),
                    options =>
                        options.Excluding(member =>
                            member.Path.EndsWith(
                                nameof(ShareCountScaleGuardReading.StoredClose),
                                StringComparison.Ordinal
                            )
                            || member.Path.EndsWith(
                                nameof(ShareCountScaleGuardReading.TakenOut),
                                StringComparison.Ordinal
                            )
                        )
                );
        }
        history
            .SelectMany(verdict =>
                verdict
                    .Proofs.SelectMany(proof => proof.Figures.Concat(proof.Checked))
                    .Concat(verdict.Guard.Figures)
                    .Concat(verdict.Guard.ChosenFrom)
                    .Concat(verdict.ForFiled)
                    .Select(figure => (figure.Filed, verdict.KnownFrom))
            )
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(pair => pair.Filed <= pair.KnownFrom);
    }

    // The verdicts that stand now.
    private static List<ShareCountScaleVerdict> Judge(
        List<ShareCountFigure> figures,
        List<ShareCountSplit> splits = null,
        decimal? close = null,
        List<ShareCountFiling> filings = null
    )
    {
        List<ShareCountScaleVerdict> Current(IEnumerable<ShareCountFigure> read) =>
            ShareCountScale
                .Judge(new ShareCountEvidence([.. read], splits ?? [], filings, (_, _) => close))
                .Where(verdict => verdict.Stands)
                .ToList();

        var verdicts = Current(figures);
        // The same figures in another order are the same filings.
        Current(Enumerable.Reverse(figures)).Should().BeEquivalentTo(verdicts);
        return verdicts;
    }

    private static ShareCountFigure Figure(
        string tag,
        string filing,
        string period,
        decimal value,
        int? decimals = null,
        string unit = "shares"
    )
    {
        var (accession, filed) = (filing.Split(' ')[0], filing.Split(' ')[1]);
        var (start, end) = (period.Split(' ')[0], period.Split(' ')[1]);
        return new ShareCountFigure(
            tag,
            unit,
            tag == ShareCountScale.CoverCount ? FactPeriodType.Instant : FactPeriodType.Duration,
            Day(start),
            Day(end),
            value,
            decimals,
            accession,
            Day(filed)
        );
    }

    private static DateOnly Day(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static decimal Number(string value) =>
        decimal.Parse(value, CultureInfo.InvariantCulture);
}
