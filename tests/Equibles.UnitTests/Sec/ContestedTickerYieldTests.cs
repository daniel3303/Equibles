using Equibles.Sec.HostedService.Services;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins when an issuer gives up a ticker another issuer's active listing also holds, on the two shapes
/// production showed: a bank whose covers moved its common stock from OBNK to OBK while SEC's directory
/// still lists OBNK under it (the OTC line is a trust's), and a REIT's preferred that its operating
/// partnership also claims without ever registering it.
/// </summary>
public class ContestedTickerYieldTests
{
    private const string BankCommon = "Common Stock, par value $5.00 per share";

    private static readonly RegisteredSymbol[] Bank =
    [
        new("OBNK", BankCommon, new DateOnly(2023, 5, 11)),
        new("OBK", BankCommon, new DateOnly(2026, 11, 16)),
    ];

    private static readonly RegisteredSymbol[] Reit =
    [
        new("SOHOB", "8.0% Series B Preferred Stock", new DateOnly(2026, 4, 15)),
        new("SOHON", "8.25% Series D Preferred Stock", new DateOnly(2026, 4, 15)),
        new("SOHO", "Common Stock, $0.01 par value", new DateOnly(2026, 1, 22)),
    ];

    [Fact]
    public void Yields_SymbolTheClaimantsCoversMovedAway_GoesToTheOtherHolder()
    {
        ContestedTickerYield
            .Yields(
                "OBNK",
                Bank,
                [
                    [],
                ]
            )
            .Should()
            .BeTrue();
    }

    [Fact]
    public void Yields_HolderWithoutRegistrations_KeepsAgainstAClaimantWhoseRegistrationMovedAway()
    {
        ContestedTickerYield.Yields("OBNK", [], [Bank]).Should().BeFalse();
    }

    [Fact]
    public void Yields_ClaimantThatNeverRegisteredIt_GoesToTheHolderWhoseNewestCoverDoes()
    {
        ContestedTickerYield.Yields("SOHOB", [], [Reit]).Should().BeTrue();
    }

    [Fact]
    public void Yields_RegistrantOfTheSymbol_KeepsIt()
    {
        ContestedTickerYield
            .Yields(
                "SOHOB",
                Reit,
                [
                    [],
                ]
            )
            .Should()
            .BeFalse();
    }

    // A symbol only an older cover stated is no current registration to cede to.
    [Fact]
    public void Yields_HolderWhoseNewestCoverOmitsTheSymbol_DoesNotTakeIt()
    {
        ContestedTickerYield.Yields("SOHO", [], [Reit]).Should().BeFalse();
    }

    [Fact]
    public void Yields_NoOtherHolder_NeverYields()
    {
        ContestedTickerYield.Yields("OBNK", Bank, []).Should().BeFalse();
    }

    [Fact]
    public void Yields_DotSpellingOfADashTicker_MatchesTheRegisteredSymbol()
    {
        // Registrations are stored in identity form, without class separators.
        RegisteredSymbol[] holder = [new("BRKB", "Class B Common Stock", new DateOnly(2026, 2, 1))];

        ContestedTickerYield.Yields("BRK.B", [], [holder]).Should().BeTrue();
    }
}
