using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// One split rule for every fact surface. Statement figures sit on the share basis of their
/// filing date because a post-split filing restates its comparatives; reading an instant count on
/// its period end instead multiplied already-restated counts again (AVGO FY2023 ×10, GOOGL FY2021
/// ×20, TSLA FY2019 ×15). The vectors below are the figures those filings report.
/// </summary>
public class FactSplitBasisTests
{
    private static readonly Guid ListingId = Guid.NewGuid();

    private static StockSplit Split(
        int year,
        int month,
        int day,
        decimal numerator,
        Guid? listingId
    ) =>
        new()
        {
            EffectiveDate = new DateOnly(year, month, day),
            Numerator = numerator,
            Denominator = 1m,
            EquityListingId = listingId,
            PriceSeriesTicker = "X",
        };

    private static FinancialFact Fact(
        decimal value,
        string unit,
        DateOnly periodEnd,
        DateOnly filed
    ) =>
        new()
        {
            Value = value,
            Unit = unit,
            PeriodStart = periodEnd,
            PeriodEnd = periodEnd,
            FiledDate = filed,
        };

    private static FactSplitKind Kind(FactTaxonomy taxonomy, string tag, string unit = "shares") =>
        FactSplitBasis.Classify(taxonomy, tag, unit);

    [Theory]
    [InlineData("USD/shares")]
    [InlineData("CAD/shares")]
    [InlineData("EUR/shares")]
    [InlineData("USD/Shares")]
    [InlineData("USD/share")]
    [InlineData("USD/Share")]
    public void Classify_ShareDenominatedRatio_IsPerShare(string unit)
    {
        Kind(FactTaxonomy.UsGaap, "EarningsPerShareDiluted", unit)
            .Should()
            .Be(FactSplitKind.PerShare);
    }

    // A split moves only a literal share denominator; commodity, currency and inverted ratios
    // stay as filed (shares/USD would even move the other way).
    [Theory]
    [InlineData("USD/bbl")]
    [InlineData("USD/MMBTU")]
    [InlineData("USD/MWh")]
    [InlineData("USD/oz")]
    [InlineData("USD/EUR")]
    [InlineData("USD/item")]
    [InlineData("USD/loan")]
    [InlineData("bbl/D")]
    [InlineData("shares/USD")]
    [InlineData("USD/Shareholder")]
    [InlineData("USD/derivativeShare")]
    [InlineData("USD/shares_unit")]
    [InlineData("MXN/pershare")]
    [InlineData("USD/oneTen-thousandthShare")]
    [InlineData("/shares")]
    [InlineData("USD/shares/shares")]
    [InlineData("USD")]
    [InlineData("pure")]
    [InlineData(null)]
    public void Classify_OtherUnits_AreSplitNeutral(string unit)
    {
        Kind(FactTaxonomy.UsGaap, "EarningsPerShareDiluted", unit).Should().Be(FactSplitKind.None);
    }

    [Theory]
    [InlineData("CommonStockSharesOutstanding")]
    [InlineData("WeightedAverageNumberOfSharesOutstandingBasic")]
    [InlineData("WeightedAverageNumberOfDilutedSharesOutstanding")]
    [InlineData("WeightedAverageNumberOfShareOutstandingBasicAndDiluted")]
    [InlineData("CommonStockSharesIssued")]
    [InlineData("TreasuryStockShares")]
    [InlineData("commonstocksharesoutstanding")]
    [InlineData("Common_Stock_Shares_Outstanding")]
    public void Classify_StatementCommonShareCount_IsStatedOnTheFilingBasis(string tag)
    {
        Kind(FactTaxonomy.UsGaap, tag).Should().Be(FactSplitKind.StatedShareCount);
    }

    [Theory]
    [InlineData("edinet:SingleClassOrdinarySharesIssued")]
    [InlineData("dart:SingleClassOrdinarySharesIssued")]
    public void IssuedCount_TwoForOneSplitBeforeFiling_PreservesTheLegalCountOnItsOwnDate(
        string tag
    )
    {
        var kind = Kind(FactTaxonomy.Custom, tag);
        var end = new DateOnly(2025, 3, 31);
        var filed = end.AddMonths(3);
        var split = Split(2025, 4, 1, 2m, ListingId);
        var count = Fact(12_810_089m, "shares", end, filed);

        var shown = FactSplitBasis.Restate(count, kind, [split], ListingId);

        kind.Should().Be(FactSplitKind.IssuedShareCount);
        shown.AsFiled.Should().BeTrue();
        shown.Unresolved.Should().BeFalse();
        shown.Adjusted.Should().BeFalse();
        shown.Value.Should().Be(count.Value);
        FactSplitBasis.BasisDate(kind, end, filed).Should().Be(end);
        FactSplitBasis
            .RestateScoped(count.Value, kind, end, filed, [split])
            .Should()
            .Be(count.Value);
    }

    // An unqualified note may count options or a single class. A raw chart keeps its filed value.
    [Fact]
    public void Restate_IfrsNoteCount_KeepsTheFiledFigureAcrossASplit()
    {
        var kind = Kind(FactTaxonomy.IfrsFull, "NumberOfSharesOutstanding");
        var fact = Fact(931_000m, "shares", new DateOnly(2021, 12, 31), new DateOnly(2022, 3, 15));

        kind.Should().Be(FactSplitKind.None);
        FactSplitBasis
            .Restate(fact, kind, [Split(2022, 1, 20, 2m, ListingId)], ListingId)
            .Value.Should()
            .Be(931_000m);
    }

    [Fact]
    public void Classify_IfrsWeightedAverageShares_IsStatedOnTheFilingBasis()
    {
        Kind(FactTaxonomy.IfrsFull, "WeightedAverageShares")
            .Should()
            .Be(FactSplitKind.StatedShareCount);
    }

    [Fact]
    public void Classify_CoverPageCount_IsObservedOnItsAsOfDate()
    {
        Kind(FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding")
            .Should()
            .Be(FactSplitKind.ObservedShareCount);
    }

    [Theory]
    [InlineData("PreferredStockSharesAuthorized")]
    [InlineData("CommonStockSharesAuthorized")]
    [InlineData("PreferredStockSharesOutstanding")]
    public void Classify_ShareQuantityASplitDoesNotMove_StaysAsFiled(string tag)
    {
        Kind(FactTaxonomy.UsGaap, tag).Should().Be(FactSplitKind.None);
    }

    [Fact]
    public void Classify_ShareCountWithoutItsConcept_Throws()
    {
        var classify = () => FactSplitBasis.Classify(null, "shares");

        classify.Should().Throw<ArgumentException>();
        FactSplitBasis.Classify(null, "USD/shares").Should().Be(FactSplitKind.PerShare);
        FactSplitBasis.Classify(null, "USD").Should().Be(FactSplitKind.None);
    }

    [Theory]
    [InlineData("weighted-average-shares-diluted", "shares", false, FactSplitKind.StatedShareCount)]
    [InlineData("eps-diluted", "EUR/shares", false, FactSplitKind.PerShare)]
    [InlineData("revenue", "EUR", false, FactSplitKind.None)]
    [InlineData("treasury-stock", "shares", true, FactSplitKind.None)]
    public void ClassifyStatementFigure_UsesTheAlias(
        string alias,
        string unit,
        bool isPoint,
        FactSplitKind kind
    )
    {
        FactSplitBasis.ClassifyStatementFigure(alias, unit, isPoint).Should().Be(kind);
    }

    // IAS 33 restates weighted counts for a post-period split; the period-end legal count is
    // not restated (IAS 10 non-adjusting event), so it is read on its own date.
    [Theory]
    [InlineData(true, FactSplitKind.ObservedShareCount)]
    [InlineData(false, FactSplitKind.StatedShareCount)]
    public void ClassifyStatementFigure_ReportShareCount_PointIsObservedOnItsDate(
        bool isPoint,
        FactSplitKind kind
    )
    {
        FactSplitBasis
            .ClassifyStatementFigure("shares-outstanding", "shares", isPoint)
            .Should()
            .Be(kind);
    }

    [Fact]
    public void Restate_TslaFy2019FromTheFy2020TenK_AppliesOnlyTheLaterSplit()
    {
        // The FY2020 10-K (filed 2021-02-08) already states FY2019 after the 2020 5:1 split.
        var splits = new[] { Split(2020, 8, 31, 5m, ListingId), Split(2022, 8, 25, 3m, ListingId) };
        var fact = Fact(
            905_000_000m,
            "shares",
            new DateOnly(2019, 12, 31),
            new DateOnly(2021, 2, 8)
        );

        var restated = FactSplitBasis.Restate(
            fact,
            FactSplitKind.StatedShareCount,
            splits,
            ListingId
        );

        restated.Value.Should().Be(2_715_000_000m);
        restated.Adjusted.Should().BeTrue();
    }

    [Fact]
    public void Restate_AvgoFy2023_OriginalAndRestatedFilingsAgree()
    {
        var splits = new[] { Split(2024, 7, 15, 10m, ListingId) };
        var yearEnd = new DateOnly(2023, 10, 29);
        var original = Fact(413_900_000m, "shares", yearEnd, new DateOnly(2023, 12, 14));
        var restatedByFy2024 = Fact(4_139_000_000m, "shares", yearEnd, new DateOnly(2024, 12, 20));

        FactSplitBasis
            .Restate(original, FactSplitKind.StatedShareCount, splits, ListingId)
            .Value.Should()
            .Be(4_139_000_000m);
        var later = FactSplitBasis.Restate(
            restatedByFy2024,
            FactSplitKind.StatedShareCount,
            splits,
            ListingId
        );
        later.Value.Should().Be(4_139_000_000m);
        later.Adjusted.Should().BeFalse();
    }

    [Fact]
    public void Restate_GooglFy2021FromTheFy2022TenK_IsAlreadyOnTodaysBasis()
    {
        var splits = new[] { Split(2022, 7, 18, 20m, ListingId) };
        var fact = Fact(
            13_242_000_000m,
            "shares",
            new DateOnly(2021, 12, 31),
            new DateOnly(2023, 2, 3)
        );

        FactSplitBasis
            .Restate(fact, FactSplitKind.StatedShareCount, splits, ListingId)
            .Value.Should()
            .Be(13_242_000_000m);
    }

    [Fact]
    public void Restate_CoverCountTakenBeforeASplitAndFiledAfterIt_UsesTheAsOfDate()
    {
        var splits = new[] { Split(2024, 6, 10, 10m, ListingId) };
        var fact = Fact(
            246_000_000m,
            "shares",
            new DateOnly(2024, 6, 5),
            new DateOnly(2024, 6, 14)
        );

        FactSplitBasis
            .Restate(fact, FactSplitKind.ObservedShareCount, splits, ListingId)
            .Value.Should()
            .Be(2_460_000_000m);
        FactSplitBasis
            .Restate(fact, FactSplitKind.StatedShareCount, splits, ListingId)
            .Value.Should()
            .Be(246_000_000m);
    }

    [Fact]
    public void Restate_PerShareFiledBeforeTheSplit_Divides()
    {
        var splits = new[] { Split(2024, 7, 15, 10m, ListingId) };
        var fact = Fact(
            39.81m,
            "USD/shares",
            new DateOnly(2023, 10, 29),
            new DateOnly(2023, 12, 14)
        );

        FactSplitBasis
            .Restate(fact, FactSplitKind.PerShare, splits, ListingId)
            .Value.Should()
            .Be(3.981m);
    }

    [Fact]
    public void Restate_SplitNeutralFact_IsNeverMoved()
    {
        var splits = new[] { Split(2024, 7, 15, 10m, ListingId) };
        var fact = Fact(
            100_000_000m,
            "shares",
            new DateOnly(2023, 10, 29),
            new DateOnly(2023, 12, 14)
        );

        var restated = FactSplitBasis.Restate(fact, FactSplitKind.None, splits, ListingId);

        restated.Value.Should().Be(100_000_000m);
        restated.IsSplitSensitive.Should().BeFalse();
    }

    [Fact]
    public void Restate_UnattributedSplitAfterTheBasisDate_KeepsTheFiledValueAsUnresolved()
    {
        var splits = new[] { Split(2024, 7, 15, 10m, listingId: null) };
        var fact = Fact(
            413_900_000m,
            "shares",
            new DateOnly(2023, 10, 29),
            new DateOnly(2023, 12, 14)
        );

        var restated = FactSplitBasis.Restate(
            fact,
            FactSplitKind.StatedShareCount,
            splits,
            ListingId
        );

        restated.Value.Should().Be(413_900_000m);
        restated.Unresolved.Should().BeTrue();
        restated.Adjusted.Should().BeFalse();
    }

    [Theory]
    [InlineData("unattributed")]
    [InlineData("invalid")]
    [InlineData("duplicate")]
    [InlineData("other-listing")]
    [InlineData("renamed")]
    public void Restate_NativeAttribution_PreservesUnresolvedValuesAndIsolatesOtherListings(
        string scope
    )
    {
        var split = new StockSplit
        {
            EquityListingId =
                scope == "unattributed" ? null
                : scope == "other-listing" ? Guid.NewGuid()
                : ListingId,
            PriceSeriesTicker = "OLD-SOURCE-SYMBOL",
            EffectiveDate = new DateOnly(2022, 7, 18),
            Numerator = scope == "invalid" ? 0 : 10m,
            Denominator = 1m,
        };
        var splits = new List<StockSplit> { split };
        if (scope == "duplicate")
            splits.Add(split);
        var fact = Fact(100m, "USD/shares", new DateOnly(2019, 12, 31), new DateOnly(2020, 1, 2));

        var restated = FactSplitBasis.Restate(fact, FactSplitKind.PerShare, splits, ListingId);

        restated.Unresolved.Should().Be(scope is "unattributed" or "invalid" or "duplicate");
        restated.Adjusted.Should().Be(scope == "renamed");
        restated.Value.Should().Be(scope == "renamed" ? 10m : 100m);
    }

    [Fact]
    public void Restate_HoneywellDilutedCounts_FollowTheConfirmedHalvingNotTheSpinOffFactors()
    {
        // The US series carries two spin-off price factors; the counts confirm only Milan's 1:2.
        StockSplit Judged(
            int month,
            int day,
            decimal numerator,
            decimal denominator,
            Guid listing,
            StockSplitShareCountEvidence evidence
        ) =>
            new()
            {
                EffectiveDate = new DateOnly(month == 10 ? 2025 : 2026, month, day),
                Numerator = numerator,
                Denominator = denominator,
                EquityListingId = listing,
                PriceSeriesTicker = "HON",
                ShareCountEvidence = evidence,
            };
        var splits = new[]
        {
            Judged(10, 30, 1061m, 1000m, ListingId, StockSplitShareCountEvidence.Contradicted),
            Judged(6, 29, 1907m, 2000m, ListingId, StockSplitShareCountEvidence.Contradicted),
            Judged(6, 29, 1m, 2m, Guid.NewGuid(), StockSplitShareCountEvidence.Confirmed),
        };
        var filed = new[]
        {
            Fact(642_500_000m, "shares", new DateOnly(2025, 9, 30), new DateOnly(2025, 10, 23)),
            Fact(638_000_000m, "shares", new DateOnly(2026, 3, 31), new DateOnly(2026, 4, 23)),
            Fact(318_600_000m, "shares", new DateOnly(2026, 6, 30), new DateOnly(2026, 7, 23)),
        };

        var restated = filed
            .Select(fact =>
                FactSplitBasis.Restate(fact, FactSplitKind.StatedShareCount, splits, ListingId)
            )
            .ToList();

        restated
            .Select(value => value.Value)
            .Should()
            .Equal(321_250_000m, 319_000_000m, 318_600_000m);
        restated.Should().OnlyContain(value => !value.Unresolved);
    }

    [Fact]
    public void Restate_AnotherListingsSplit_DoesNotMoveThisListing()
    {
        var splits = new[] { Split(2024, 7, 15, 10m, Guid.NewGuid()) };
        var fact = Fact(
            413_900_000m,
            "shares",
            new DateOnly(2023, 10, 29),
            new DateOnly(2023, 12, 14)
        );

        var restated = FactSplitBasis.Restate(
            fact,
            FactSplitKind.StatedShareCount,
            splits,
            ListingId
        );

        restated.Value.Should().Be(413_900_000m);
        restated.Unresolved.Should().BeFalse();
    }

    // A figure set against stored closes needs the series' own basis, price-only factors included.
    [Fact]
    public void RestateScoped_KeepsAPriceOnlyFactor_TheStoredClosesCarry()
    {
        var spinOff = new StockSplit
        {
            EffectiveDate = new DateOnly(2025, 10, 30),
            Numerator = 1061m,
            Denominator = 1000m,
            ShareCountEvidence = StockSplitShareCountEvidence.Contradicted,
        };

        FactSplitBasis
            .RestateScoped(
                10.61m,
                FactSplitKind.PerShare,
                new DateOnly(2025, 9, 30),
                new DateOnly(2025, 10, 23),
                [spinOff]
            )
            .Should()
            .Be(10m);
    }

    private static StockSplit JudgedSplit(
        DateOnly effective,
        decimal numerator,
        decimal denominator,
        StockSplitPerShareEvidence? perShare,
        StockSplitShareCountEvidence? shareCount = null
    ) =>
        new()
        {
            EffectiveDate = effective,
            Numerator = numerator,
            Denominator = denominator,
            EquityListingId = ListingId,
            PriceSeriesTicker = "X",
            PerShareEvidence = perShare,
            ShareCountEvidence = shareCount,
        };

    [Fact]
    public void Restate_AnEventTheComparativesLeftAlone_KeepsEveryFiledFigure()
    {
        // AstraZeneca's receipt-ratio change and Sturm Ruger's split that never happened.
        var yearEnd = new DateOnly(2022, 12, 31);
        var astraZeneca = new[]
        {
            JudgedSplit(new DateOnly(2026, 2, 2), 1m, 2m, StockSplitPerShareEvidence.Unmoved),
        };
        var ruger = new[]
        {
            JudgedSplit(
                new DateOnly(2025, 10, 24),
                374m,
                1000m,
                StockSplitPerShareEvidence.Unmoved
            ),
        };

        decimal Shown(
            decimal value,
            FactSplitKind kind,
            DateOnly filed,
            IReadOnlyCollection<StockSplit> splits
        )
        {
            var restated = FactSplitBasis.Restate(value, kind, yearEnd, filed, splits, ListingId);
            restated.Adjusted.Should().BeFalse();
            restated.Unresolved.Should().BeFalse();
            return restated.Value;
        }

        var azFiled = new DateOnly(2025, 2, 18);
        Shown(2.11m, FactSplitKind.PerShare, azFiled, astraZeneca).Should().Be(2.11m);
        // The weighted average those earnings are divided by is counted in the same shares.
        Shown(1_560_000_000m, FactSplitKind.StatedShareCount, azFiled, astraZeneca)
            .Should()
            .Be(1_560_000_000m);
        Shown(4.96m, FactSplitKind.PerShare, new DateOnly(2025, 2, 19), ruger).Should().Be(4.96m);
    }

    [Fact]
    public void Restate_VisionMarinesThreeLaterConsolidations_StillMultiply()
    {
        // Undecided by its comparatives, so they apply as before: -2,228.34 for FY2023, times 40, 10 and 10.
        var splits = new[]
        {
            JudgedSplit(new DateOnly(2025, 3, 31), 1m, 10m, null),
            JudgedSplit(new DateOnly(2026, 1, 14), 1m, 40m, null),
            JudgedSplit(new DateOnly(2026, 6, 17), 1m, 10m, null),
            JudgedSplit(new DateOnly(2026, 8, 26), 1m, 10m, null),
        };

        FactSplitBasis
            .Restate(
                -2228.34m,
                FactSplitKind.PerShare,
                new DateOnly(2023, 8, 31),
                new DateOnly(2025, 11, 28),
                splits,
                ListingId
            )
            .Value.Should()
            .Be(-8_913_360m);
    }

    [Fact]
    public void Restate_AnEventOneWitnessConfirms_AppliesWhateverTheOtherSays()
    {
        DateOnly effective = new(2024, 2, 16),
            yearEnd = new(2022, 12, 31),
            filed = new(2023, 3, 30);
        decimal Shown(FactSplitKind kind, StockSplit split) =>
            FactSplitBasis.Restate(10m, kind, yearEnd, filed, [split], ListingId).Value;

        // The counts moved; the issuer filed its old comparatives again without restating them.
        var counted = JudgedSplit(
            effective,
            1m,
            10m,
            StockSplitPerShareEvidence.Unmoved,
            StockSplitShareCountEvidence.Confirmed
        );
        Shown(FactSplitKind.PerShare, counted).Should().Be(100m);
        Shown(FactSplitKind.StatedShareCount, counted).Should().Be(1m);

        // Earnings per receipt were restated for a ratio change that left the share count alone.
        var perReceipt = JudgedSplit(
            effective,
            1m,
            10m,
            StockSplitPerShareEvidence.Moved,
            StockSplitShareCountEvidence.Contradicted
        );
        Shown(FactSplitKind.PerShare, perReceipt).Should().Be(100m);
        Shown(FactSplitKind.StatedShareCount, perReceipt).Should().Be(10m);
        Shown(FactSplitKind.ObservedShareCount, perReceipt).Should().Be(10m);
    }

    // Embraer's 4:1 split of its receipts of November 2026, and the figures of its report before it.
    [Theory]
    [InlineData(null, null, 0.48, 740_464_724, 734_600_000)]
    [InlineData(StockSplitPerShareEvidence.Unmoved, null, 0.48, 740_464_724, 734_600_000)]
    // A measured verdict outweighs the report: the issuer states its earnings per receipt, or its count did move.
    [InlineData(StockSplitPerShareEvidence.Moved, null, 0.12, 2_961_858_896, 2_938_400_000)]
    [InlineData(null, StockSplitShareCountEvidence.Confirmed, 0.12, 2_961_858_896, 2_938_400_000)]
    [InlineData(null, StockSplitShareCountEvidence.Contradicted, 0.48, 740_464_724, 734_600_000)]
    [InlineData(
        StockSplitPerShareEvidence.Moved,
        StockSplitShareCountEvidence.Contradicted,
        0.12,
        740_464_724,
        734_600_000
    )]
    public void Restate_ARatioTheIssuerGivesToItsReceipts_MovesNothingUnlessItsFiguresDid(
        StockSplitPerShareEvidence? perShare,
        StockSplitShareCountEvidence? count,
        decimal earnings,
        decimal outstanding,
        decimal weighted
    )
    {
        var split = JudgedSplit(new DateOnly(2026, 11, 16), 4m, 1m, perShare, count);
        split.DepositaryRatioOnly = true;
        decimal Shown(decimal value, FactSplitKind kind) =>
            FactSplitBasis
                .Restate(
                    value,
                    kind,
                    new DateOnly(2025, 12, 31),
                    new DateOnly(2026, 3, 30),
                    [split],
                    ListingId
                )
                .Value;

        Shown(0.48m, FactSplitKind.PerShare).Should().Be(earnings);
        Shown(740_464_724m, FactSplitKind.ObservedShareCount).Should().Be(outstanding);
        Shown(734_600_000m, FactSplitKind.StatedShareCount).Should().Be(weighted);
    }

    // The guard for consolidations that return cash is for a verdict measured on earnings, which such a one leaves alone. A report that gives
    // the ratio to the receipts says that no share was cancelled, however small the ratio.
    [Theory]
    [InlineData(true, null, 100_000_000)]
    [InlineData(true, StockSplitPerShareEvidence.Unmoved, 100_000_000)]
    [InlineData(null, StockSplitPerShareEvidence.Unmoved, 125_000_000)]
    public void Restate_ASmallRatioOfTheReceipts_LeavesTheLiteralCount(
        bool? depositaryRatioOnly,
        StockSplitPerShareEvidence? perShare,
        decimal expected
    )
    {
        var split = JudgedSplit(new DateOnly(2026, 6, 1), 5m, 4m, perShare);
        split.DepositaryRatioOnly = depositaryRatioOnly;

        FactSplitBasis
            .Restate(
                100_000_000m,
                FactSplitKind.ObservedShareCount,
                new DateOnly(2025, 12, 31),
                new DateOnly(2026, 3, 30),
                [split],
                ListingId
            )
            .Value.Should()
            .Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void Restate_ARatioOfTheSharesThemselves_StillMoves(bool? depositaryRatioOnly)
    {
        var split = JudgedSplit(new DateOnly(2026, 11, 16), 4m, 1m, null);
        split.DepositaryRatioOnly = depositaryRatioOnly;

        FactSplitBasis
            .Restate(
                0.48m,
                FactSplitKind.PerShare,
                new DateOnly(2025, 12, 31),
                new DateOnly(2026, 3, 30),
                [split],
                ListingId
            )
            .Value.Should()
            .Be(0.12m);
    }

    [Fact]
    public void Restate_AnUnattributedRowTheComparativesRefute_LeavesNothingUnresolved()
    {
        var split = JudgedSplit(
            new DateOnly(2025, 10, 24),
            374m,
            1000m,
            StockSplitPerShareEvidence.Unmoved
        );
        split.EquityListingId = null;
        var fact = Fact(4.96m, "USD/shares", new DateOnly(2022, 12, 31), new DateOnly(2025, 2, 19));

        var restated = FactSplitBasis.Restate(fact, FactSplitKind.PerShare, [split], ListingId);

        restated.Value.Should().Be(4.96m);
        restated.Unresolved.Should().BeFalse();
    }

    [Fact]
    public void Restate_ThomsonReutersConsolidationWithACashReturn_StillMovesTheLiteralCount()
    {
        // Earnings per share are not restated for it (IAS 33.29), yet the shares were cancelled.
        var split = JudgedSplit(
            new DateOnly(2026, 5, 4),
            1m,
            1.015682m,
            StockSplitPerShareEvidence.Unmoved
        );
        DateOnly yearEnd = new(2025, 12, 31),
            filed = new(2026, 3, 5);
        FactSplitRestatement Shown(decimal value, FactSplitKind kind) =>
            FactSplitBasis.Restate(value, kind, yearEnd, filed, [split], ListingId);

        Shown(3.34m, FactSplitKind.PerShare).Value.Should().Be(3.34m);
        Shown(444_962_490m, FactSplitKind.ObservedShareCount)
            .Value.Should()
            .BeApproximately(438_092_326m, 1m);
    }
}
