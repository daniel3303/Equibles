using Equibles.CommonStocks.BusinessLogic.CusipHandover;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class CusipAliasRuleTests
{
    private const string Rights = "000009118";

    [Fact]
    public void LastNamedSpan_TwoNamedSymbolsTieForLatestDate_ReturnsNull()
    {
        var evidence = new CusipHandoverScenario("MAIN", "000009100")
            .Span(Rights, "RTS", "2017-07-03", "2017-09-01")
            .Span(Rights, "WTS", "2017-07-10", "2017-09-01")
            .Registered("RTS", "Rights to receive one share")
            .Registered("WTS", "Warrants to purchase one share")
            .Evidence();

        CusipAliasRule.LastNamedSpan(evidence, Rights).Should().BeNull();
    }

    [Fact]
    public void LastNamedSpan_SingleWinnerAfterEarlierSymbolAndPlaceholder_ReturnsWinner()
    {
        var evidence = new CusipHandoverScenario("MAIN", "000009100")
            .Span(Rights, "RTS", "2017-07-03", "2017-09-01")
            .Span(Rights, "RTSF", "2017-09-05", "2018-03-08")
            .Span(Rights, "RTSXXXX", "2018-03-09", "2018-03-12")
            .Registered("RTS", "Rights to receive one share")
            .Listed("RTSF")
            .Evidence();

        var span = CusipAliasRule.LastNamedSpan(evidence, Rights);

        span.Should().NotBeNull();
        span.Symbol.Should().Be("RTSF");
        span.Last.Should().Be(new DateOnly(2018, 3, 8));
    }

    [Fact]
    public void LastNamedSpan_TiedSpansUnderTheSameSymbol_ReturnsTheSpan()
    {
        var evidence = new CusipHandoverScenario("MAIN", "000009100")
            .Span(Rights, "rts", "2017-07-03", "2017-09-01")
            .Span(Rights, "RTS", "2017-07-10", "2017-09-01")
            .Registered("RTS", "Rights to receive one share")
            .Evidence();

        var span = CusipAliasRule.LastNamedSpan(evidence, Rights);

        span.Should().NotBeNull();
        span.Symbol.Should().Be("RTS");
        span.Last.Should().Be(new DateOnly(2017, 9, 1));
    }
}
