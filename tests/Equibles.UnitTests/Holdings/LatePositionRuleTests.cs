using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;

namespace Equibles.UnitTests.Holdings;

public class LatePositionRuleTests
{
    private static readonly DateOnly Filed = new(2024, 5, 1);
    private static readonly LatePositionRule.Evidence Ready = new(
        true,
        false,
        true,
        100,
        null,
        [],
        null,
        null,
        false
    );

    private static LateCusipPosition Judge(
        LatePositionRule.Evidence evidence,
        long? value = 10000,
        long shares = 100,
        bool corroborated = false,
        DateOnly? filed = null
    )
    {
        var row = new LateCusipPosition
        {
            RawShares = shares,
            RawValue = value,
            SourceComplete = true,
            FilingDate = filed ?? Filed,
            UnitCorroborated = corroborated,
        };
        LatePositionRule.Judge(row, evidence);
        return row;
    }

    [Theory]
    [InlineData(9000L, LatePositionReason.Fit)]
    [InlineData(11000L, LatePositionReason.Fit)]
    [InlineData(8999L, LatePositionReason.OffPrice)]
    [InlineData(11001L, LatePositionReason.OffPrice)]
    [InlineData(999L, LatePositionReason.Untested)]
    [InlineData(null, LatePositionReason.Untested)]
    public void Judge_MatureQuarter_UsesRawPrices(long? value, LatePositionReason expected)
    {
        var row = Judge(Ready, value);
        row.Reason.Should().Be(expected);
        row.PublishedShares.Should().Be(expected == LatePositionReason.OffPrice ? 0 : 100);
    }

    [Fact]
    public void Judge_IncompleteEvidenceAndHolds_OverrideFit()
    {
        Judge(Ready with { Complete = false }).Reason.Should().Be(LatePositionReason.Pending);
        Judge(Ready with { Held = true }).Reason.Should().Be(LatePositionReason.Held);
        Judge(Ready with { Ready = false, Held = true }).PublishedShares.Should().Be(0);
    }

    [Fact]
    public void Judge_Unread_OnlyAPricedFitIsProvisional()
    {
        var unread = Ready with { Ready = false };
        Judge(unread).Reason.Should().Be(LatePositionReason.Provisional);
        Judge(unread, 8000).Reason.Should().Be(LatePositionReason.Pending);
        Judge(unread with { LivePrice = null }).PublishedShares.Should().Be(0);
        Judge(unread, 0).PublishedShares.Should().Be(0);
    }

    [Fact]
    public void Judge_StaleRequiresIndependentPriorPrice_CarryClearsOnlyOnCurrentFit()
    {
        var stale = Ready with { PriorPrice = 80 };
        Judge(stale, 8160).Reason.Should().Be(LatePositionReason.Stale);
        Judge(stale, 8161).Reason.Should().Be(LatePositionReason.OffPrice);
        var carry = stale with { Carry = true };
        Judge(carry, 8000).Reason.Should().Be(LatePositionReason.Carried);
        Judge(carry, null).PublishedShares.Should().Be(0);
        Judge(carry with { LivePrice = null }).CarriesOffPrice.Should().BeTrue();
        Judge(carry).CarriesOffPrice.Should().BeFalse();
    }

    [Theory]
    [InlineData(10000, false, 100, 100, LatePositionReason.Fit)]
    [InlineData(20000, false, 90, 200, LatePositionReason.Fit)]
    [InlineData(5000, false, 100, 0, LatePositionReason.UnitsUnclear)]
    [InlineData(0, true, 100, 200, LatePositionReason.Untested)]
    [InlineData(0, true, 99, 0, LatePositionReason.UnitsUnclear)]
    [InlineData(0, false, 100, 0, LatePositionReason.UnitsUnclear)]
    public void Judge_Split_ChecksNewBasisBeforeConverting(
        long value,
        bool confirmed,
        long prior,
        long shares,
        LatePositionReason reason
    )
    {
        var evidence = Ready with
        {
            Splits = [new LateCusipSplitEvent(new(2024, 2, 1), 2m, confirmed)],
            LastCount = prior,
        };
        var row = Judge(evidence, value);
        row.Reason.Should().Be(reason);
        row.PublishedShares.Should().Be(shares);
        row.RawShares.Should().Be(100);
    }

    [Fact]
    public void Judge_UnknownFactorOrMixedConfirmation_CannotConvertOnCountAlone()
    {
        var split = new LateCusipSplitEvent(new(2024, 1, 1), null, true);
        Judge(Ready with { Splits = [split] }).Reason.Should().Be(LatePositionReason.UnitsUnclear);
        var mixed = Ready with
        {
            LastCount = 100,
            Splits = [split with { Ratio = 2m }, new(new(2024, 2, 1), 2m, false)],
        };
        Judge(mixed, null).PublishedShares.Should().Be(0);
        Judge(mixed with { Splits = [split with { Ratio = 1.25m }] }, null)
            .PublishedShares.Should()
            .Be(100);
    }

    [Theory]
    [InlineData(49, 490, false, LatePositionReason.Untested, null)]
    [InlineData(50, 500, false, LatePositionReason.Fit, null)]
    [InlineData(50, 500, true, LatePositionReason.Fit, 50000L)]
    public void Judge_FloorsInSelectedUnit_ChangesDollarsOnlyWhenCorroborated(
        long raw,
        long shares,
        bool corroborated,
        LatePositionReason reason,
        long? dollars
    )
    {
        var row = Judge(Ready, raw, shares, corroborated);
        row.InDollars.Should().BeFalse();
        row.Reason.Should().Be(reason);
        row.PublishedFiledValue.Should().Be(dollars);
        Judge(Ready with { ReceiptRatio = 1000 }, raw, shares).PublishedShares.Should().Be(0);
    }

    [Fact]
    public void Judge_OlderFiling_ChangingToDollarsCannotCreateAFallback()
    {
        var row = Judge(Ready, filed: new(2022, 2, 1));
        row.Reason.Should().Be(LatePositionReason.Fit);
        row.InDollars.Should().BeTrue();
        row.PublishedFiledValue.Should().BeNull();
    }
}
