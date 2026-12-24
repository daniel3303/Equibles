using Equibles.Holdings.Repositories.Models;

namespace Equibles.UnitTests.Holdings;

public class BacktestLeftOutTests
{
    private const string Ending = "confirmed in our price history. Not used in rankings.";

    [Theory]
    [InlineData(
        "TACK",
        "leaves out TACK, at most 0.02% of the portfolio, because its stock split is not"
    )]
    [InlineData(
        "TACK TACK",
        "leaves out TACK, at most 0.02% of the portfolio, because its stock splits are not"
    )]
    [InlineData(
        "TACK SPRB",
        "leaves out TACK and SPRB, at most 0.02% of the portfolio, because their stock splits are not"
    )]
    [InlineData(
        "TACK SPRB VSEE",
        "leaves out TACK, SPRB and VSEE, at most 0.02% of the portfolio, because their stock splits are not"
    )]
    [InlineData(
        "TACK SPRB TACK VSEE NCL OIO",
        "leaves out 5 stocks (TACK, SPRB, VSEE and 2 more), at most 0.02% of the portfolio, because their stock splits are not"
    )]
    public void Note_NamesEachStockOnceAndAtMostThree(string splits, string expected)
    {
        LeftOut(0.02m, splits).Note.Should().Be($"Partial: {expected} {Ending}");
    }

    [Fact]
    public void Note_WholeHundredths_KeepsBothDecimals()
    {
        LeftOut(0.1m, "TACK").Note.Should().Contain("at most 0.10% of the portfolio");
    }

    private static BacktestLeftOut LeftOut(decimal maximumPercent, string splits) =>
        new(
            splits
                .Split(' ')
                .Select((ticker, day) => new BacktestBlockingSplit(ticker, new(2026, 3, day + 1)))
                .ToList(),
            maximumPercent
        );
}
