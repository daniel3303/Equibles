using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class ConvertedCusipChainTests
{
    private const string Old = "000001100";
    private const string Middle = "000005100";
    private const string Main = "000009100";
    private static readonly ChainedCusip ToMiddle = new(Middle, new(2022, 1, 4));
    private static readonly ChainedCusip ToMain = new(Main, new(2024, 2, 16));

    private readonly List<CusipSpan> _spans =
    [
        new(Old, "OLD", new(2018, 1, 2), new(2022, 1, 3)),
        new(Middle, "OLD", new(2022, 1, 4), new(2024, 2, 15)),
        new(Main, "CO", new(2024, 2, 16), new(2026, 11, 30)),
    ];
    private readonly List<CusipHandoverHop> _hops = [new("OLD", Middle, new(2022, 1, 4))];
    private readonly List<string> _known = [Old, Middle, Main];

    [Fact]
    public void Read_NothingHandedOver_FollowsTheVerdictAndTheArchive()
    {
        var chain = Read();

        chain.Numbers.Should().Equal(ToMiddle, ToMain);
        chain.Status.Should().Be(LateCusipChainStatus.Complete);
    }

    [Fact]
    public void Read_NextNumberIsNotTheIssuersAnyMore_IsDisputed()
    {
        _known.Remove(Middle);

        Read().Status.Should().Be(LateCusipChainStatus.Disputed);
    }

    [Fact]
    public void Read_TwoVerdictsNameDifferentNumbers_IsDisputed()
    {
        _hops.Add(new("OLD2", Main, new(2024, 2, 16)));

        Read().Status.Should().Be(LateCusipChainStatus.Disputed);
    }

    [Fact]
    public void Read_ArchiveNeverPairsTheNumberWithTheSymbol_IsAGap()
    {
        _hops[0] = _hops[0] with { Symbol = "ELSE" };

        Read().Status.Should().Be(LateCusipChainStatus.Gap);
    }

    [Fact]
    public void Read_ChainHandedOverWithoutAVerdict_IsKeptAsEvidenceOnly()
    {
        _hops.Clear();

        var chain = Read(ToMiddle);

        chain.Numbers.Should().Equal(ToMiddle);
        chain.Status.Should().Be(LateCusipChainStatus.Unproven);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(45)]
    public void Read_LaterHopMoved_IsDisputedAndKeepsTheOriginalDay(int days)
    {
        var other = ToMain with { StartsOn = ToMain.StartsOn.AddDays(days) };

        var chain = Read(ToMiddle, other);

        chain.Status.Should().Be(LateCusipChainStatus.Disputed);
        chain.Numbers.Should().Equal(ToMiddle, other);
    }

    [Fact]
    public void Read_QuietDaysBetweenNumbers_AreNotConflictingDates()
    {
        _spans[0] = _spans[0] with { Last = ToMiddle.StartsOn.AddDays(-5) };

        Read(ToMiddle, ToMain).Status.Should().Be(LateCusipChainStatus.Complete);
    }

    [Fact]
    public void Read_NoCurrentMain_CannotConfirmWhereTheChainEnds()
    {
        var chain = ConvertedCusipChain.Read(
            Old,
            [ToMiddle, ToMain],
            _hops,
            new CusipChainWalk(new CusipSpanArchive(_spans), "CO", null, _known),
            null
        );

        chain.Status.Should().Be(LateCusipChainStatus.Gap);
    }

    [Fact]
    public void Read_VerdictHasNoDay_TheArchiveDatesTheSameNumber()
    {
        _hops[0] = _hops[0] with { NextStartsOn = null };

        var chain = Read();

        chain.Numbers.Should().Equal(ToMiddle, ToMain);
        chain.Status.Should().Be(LateCusipChainStatus.Complete);
    }

    [Fact]
    public void Read_ChainHandedOverNamesAnotherNumberThanTheVerdict_IsDisputedAndKept()
    {
        var chain = Read(ToMain);

        chain.Numbers.Should().Equal(ToMain);
        chain.Status.Should().Be(LateCusipChainStatus.Disputed);
    }

    [Fact]
    public void Read_MainNumberIsNotInTheArchiveYet_IsAGapWithWhatIsKnown()
    {
        _spans.RemoveAt(2);

        var chain = Read();

        chain.Numbers.Should().Equal(ToMiddle);
        chain.Status.Should().Be(LateCusipChainStatus.Gap);
    }

    private ConvertedCusipChain Read(params ChainedCusip[] stored) =>
        ConvertedCusipChain.Read(
            Old,
            stored,
            _hops,
            new CusipChainWalk(new CusipSpanArchive(_spans), "CO", Main, _known),
            Main
        );
}
