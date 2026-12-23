using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins the unit-mismatch predicate both writers of CommonStock.SharesOutStanding share. It must
/// separate two regimes: legitimate same-unit divergences (corporate-action lags, at most a few
/// hundred x) where the EDGAR cover-page count must stay authoritative, and different-unit pairs
/// (ordinary shares vs ADSs, garbage counts — observed 458x to 80,000x) where reconciling onto the
/// EDGAR count inflates market cap by the full ratio while leaving the stored pair self-consistent,
/// invisible to the derived-price scan (AKTX stored $998B against a true ~$27M).
/// </summary>
public class ShareBasisPlausibilityUnitMismatchTests
{
    [Fact]
    public void IsUnitMismatch_OrdinarySharesAgainstAdsCount_Fires()
    {
        // AKTX's shape: the 10-Q cover page counts 91.57B ordinary shares while the price feed's base is
        // the ~2.5M listed ADSs (80,000 ordinary per ADS) — a ~37,000x disagreement.
        ShareBasisPlausibility.IsUnitMismatch(91_567_009_533L, 2_477_000L).Should().BeTrue();
    }

    [Fact]
    public void IsUnitMismatch_GarbageSmallEdgarCount_FiresInTheOtherDirection()
    {
        // ABTC's shape: a stored cover-page count ~458x SMALLER than the listed-security base.
        // The predicate is direction-agnostic — either side may hold the larger figure.
        ShareBasisPlausibility.IsUnitMismatch(1_000_000L, 458_000_000L).Should().BeTrue();
    }

    [Fact]
    public void IsUnitMismatch_ReverseSplitLag_DoesNotFire()
    {
        // COPR's shape (#3575): The price feed lags a 1-for-20 reverse split, so its base is 20x the
        // EDGAR count. EDGAR is RIGHT here — the rescale must proceed, the guard must stay out.
        ShareBasisPlausibility.IsUnitMismatch(5_000_000L, 100_000_000L).Should().BeFalse();
    }

    [Fact]
    public void IsUnitMismatch_MultiClassQuotedClassBase_DoesNotFire()
    {
        // GOOGL's shape: EDGAR's entity total vs the price feed's quoted-class count differ ~2x. Same
        // unit, different scopes — the rescale handles this; the guard must not interfere.
        ShareBasisPlausibility.IsUnitMismatch(12_116_000_000L, 5_826_000_000L).Should().BeFalse();
    }

    [Fact]
    public void IsUnitMismatch_ExactThreshold_Fires()
    {
        // The boundary is inclusive: at exactly MaxPlausibleSameUnitRatio the pair is treated as
        // different units.
        var threshold = (long)ShareBasisPlausibility.MaxPlausibleSameUnitRatio;
        ShareBasisPlausibility.IsUnitMismatch(threshold * 1_000_000L, 1_000_000L).Should().BeTrue();
        ShareBasisPlausibility.IsUnitMismatch(1_000_000L, threshold * 1_000_000L).Should().BeTrue();
    }

    [Fact]
    public void IsUnitMismatch_JustUnderThreshold_DoesNotFire()
    {
        var justUnder = (long)ShareBasisPlausibility.MaxPlausibleSameUnitRatio - 1;
        ShareBasisPlausibility
            .IsUnitMismatch(justUnder * 1_000_000L, 1_000_000L)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(0L, 1_000_000L)]
    [InlineData(1_000_000L, 0L)]
    [InlineData(-1L, 1_000_000L)]
    [InlineData(1_000_000L, -1L)]
    public void IsUnitMismatch_MissingCount_DoesNotFire(long countA, long countB)
    {
        // A missing (zero/negative) count is absence of evidence, not evidence of a mismatch.
        ShareBasisPlausibility.IsUnitMismatch(countA, countB).Should().BeFalse();
    }

    // QH as production held it: 996,950,139 ordinary shares on its cover page, a title of 900
    // ordinary shares per receipt, and a feed share base of 88,028,561,135 that the stored
    // $290B cap was built on at the price of one receipt.
    [Fact]
    public void CountsUnderlyingShares_FeedOnTheOrdinaryBasisOfAHighRatioReceipt_IsTrue()
    {
        ShareBasisPlausibility
            .CountsUnderlyingShares(996_950_139, 900, 88_028_561_135)
            .Should()
            .BeTrue();
    }

    // 1.5B ordinary shares typed in thousands on the cover page, 15 per receipt, and a feed that
    // counts the 100M receipts correctly: the same two ratios as the defect. The figures cannot
    // tell them apart, which is why the caller passes only a count the filing's balance sheet
    // corroborates (SharesOutstandingProviderCorroboratedCountTests).
    [Fact]
    public void CountsUnderlyingShares_CannotTellAnUnderstatedCoverCount_SoTheCountMustBeCorroborated()
    {
        ShareBasisPlausibility.CountsUnderlyingShares(1_500_000, 15, 100_000_000).Should().BeTrue();
    }

    [Theory]
    // The feed counts receipts, as it does for nearly every depositary listing: far below the
    // cover-page count, so not the same unit as it.
    [InlineData(996_950_139, 900, 1_107_722)]
    // The same receipt count after a large issuance the cover page has not caught up with.
    [InlineData(996_950_139, 900, 3_260_317)]
    // A cover-page count off any real basis (a filer's "7") proves nothing about the feed.
    [InlineData(7, 20, 1_187_173_788)]
    // A small ratio hides inside the same-unit tolerance: the feed counting ordinary shares of a
    // 13-per-receipt listing cannot be told from a receipt count the cover page lags.
    [InlineData(1_478_124_405, 13, 1_478_124_405)]
    // One share per receipt, a missing ratio and missing counts are never evidence.
    [InlineData(996_950_139, 1, 88_028_561_135)]
    [InlineData(996_950_139, 0, 88_028_561_135)]
    [InlineData(0, 900, 88_028_561_135)]
    [InlineData(996_950_139, 900, 0)]
    public void CountsUnderlyingShares_ReceiptBasisOrNoEvidence_IsFalse(
        long underlyingShares,
        long sharesPerReceipt,
        long feedShareBase
    )
    {
        ShareBasisPlausibility
            .CountsUnderlyingShares(underlyingShares, sharesPerReceipt, feedShareBase)
            .Should()
            .BeFalse();
    }
}
