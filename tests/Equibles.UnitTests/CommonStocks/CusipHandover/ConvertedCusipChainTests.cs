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

    // The verdict vouches for the middle number only. The walk ends there once the one after it is
    // another issuer's, and what was stored beyond it would pass that number for the live one.
    [Theory]
    [InlineData(true, LateCusipChainStatus.Complete)]
    [InlineData(false, LateCusipChainStatus.Disputed)]
    public void Read_ALaterStoredNumberMovedToAnotherIssuer_IsDisputedAndKept(
        bool isHeld,
        LateCusipChainStatus status
    )
    {
        var (third, toThird, toLast) = AddThird();
        if (!isHeld)
            _known.Remove(third);

        var chain = Read(ToMiddle, toThird, toLast);

        chain.Status.Should().Be(status);
        chain.Numbers.Should().Equal(ToMiddle, toThird, toLast);
    }

    // No stretch of the old number starts a walk here, so only the stored chain reaches the main one.
    [Fact]
    public void Read_AStoredNumberMovedAndNothingIsWalked_IsDisputed()
    {
        var (third, toThird, toLast) = AddThird();
        _hops[0] = _hops[0] with { Symbol = "ELSE", LastSettledOn = new(2022, 1, 3) };
        Read(ToMiddle, toThird, toLast).Status.Should().Be(LateCusipChainStatus.Complete);

        _known.Remove(third);

        Read(ToMiddle, toThird, toLast).Status.Should().Be(LateCusipChainStatus.Disputed);
    }

    // The conversion knows no more than its own walk found, which can be nothing at all; the quarter pass
    // can confirm the rest.
    [Theory]
    [InlineData(0, LateCusipChainStatus.Gap)]
    [InlineData(1, LateCusipChainStatus.Gap)]
    [InlineData(3, LateCusipChainStatus.Complete)]
    public void AtConversion_TheWalkEndsBeforeTheStoredChain_IsAGap(
        int walked,
        LateCusipChainStatus status
    )
    {
        var (_, toThird, toLast) = AddThird();
        ChainedCusip[] stored = [ToMiddle, toThird, toLast];

        var chain = ConvertedCusipChain.AtConversion(
            new ProvenPredecessor(
                "OLD",
                Old,
                new(2018, 1, 2),
                new(2022, 1, 3),
                CusipHandoverProof.OwnRecord,
                ProofSource: null,
                Middle
            )
            {
                NextStartsOn = ToMiddle.StartsOn,
                Chain = stored[..walked],
            },
            stored,
            storedLast: new(2022, 1, 3),
            aliasLast: null,
            Main
        );

        chain.Status.Should().Be(status);
        chain.Numbers.Should().Equal(stored);
    }

    // Nothing lies between the two numbers, and the last one is the issuer's own main number.
    [Fact]
    public void AtConversion_OnlyTheMainNumberIsStored_NeedsNoWalk()
    {
        var chain = ConvertedCusipChain.AtConversion(
            new ProvenPredecessor(
                "CO",
                Middle,
                ToMiddle.StartsOn,
                new(2024, 2, 15),
                CusipHandoverProof.OwnRecord,
                ProofSource: null,
                Main
            )
            {
                NextStartsOn = ToMain.StartsOn,
            },
            [ToMain],
            storedLast: new(2024, 2, 15),
            aliasLast: null,
            Main
        );

        chain.Status.Should().Be(LateCusipChainStatus.Complete);
    }

    // Puts one more number between the middle one and the main one.
    private (string Third, ChainedCusip ToThird, ChainedCusip ToLast) AddThird()
    {
        const string third = "000007100";
        var toThird = new ChainedCusip(third, new(2024, 2, 16));
        var toLast = new ChainedCusip(Main, new(2025, 3, 3));
        _spans[2] = new(third, "OLD", toThird.StartsOn, new(2025, 3, 2));
        _spans.Add(new(Main, "CO", toLast.StartsOn, new(2026, 11, 30)));
        _known.Add(third);
        return (third, toThird, toLast);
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
