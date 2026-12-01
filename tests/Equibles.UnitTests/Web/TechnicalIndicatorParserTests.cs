using Equibles.Prices.Repositories.Technicals;

namespace Equibles.UnitTests.Web;

public class TechnicalIndicatorParserTests
{
    [Fact]
    public void Parse_IdsWithAndWithoutParameters_FillsDefaultsAndKeepsOrder()
    {
        var (requests, error) = TechnicalIndicatorParser.Parse("rsi, sma(50), macd(5,35,5), obv");

        error.Should().BeNull();
        requests
            .Select(request => request.Key)
            .Should()
            .Equal("rsi(14)", "sma(50)", "macd(5,35,5)", "obv");
        requests
            .Select(request => request.Label)
            .Should()
            .Equal("RSI(14)", "SMA(50)", "MACD(5,35,5)", "OBV");
    }

    [Fact]
    public void Parse_AJsonArraySentAsOneString_ReadsAsItsElements()
    {
        var (requests, error) = TechnicalIndicatorParser.Parse([
            "[\"rsi(14)\", \"sma(50)\", \"macd(12,26,9)\"]",
        ]);

        error.Should().BeNull();
        requests
            .Select(request => request.Key)
            .Should()
            .Equal("rsi(14)", "sma(50)", "macd(12,26,9)");
    }

    [Fact]
    public void Parse_BracketsThatAreNotJson_StillNameTheUnknownId()
    {
        var (_, error) = TechnicalIndicatorParser.Parse("[rsi, sma(50)]");

        error.Should().StartWith("Unknown indicator '[rsi'.");
    }

    [Fact]
    public void Parse_NamedParameters_MatchByNameOrPeriodStem()
    {
        var (requests, error) = TechnicalIndicatorParser.Parse(
            "bbands(stdDev=2.5, period=10), stoch(k=5), macd(slow=30)"
        );

        error.Should().BeNull();
        requests
            .Select(request => request.Key)
            .Should()
            .Equal("bbands(10,2.5)", "stoch(5,3)", "macd(12,30,9)");
    }

    [Fact]
    public void Parse_AliasesAndListItems_ResolveToTheCatalogueIds()
    {
        var (requests, error) = TechnicalIndicatorParser.Parse([
            "Bollinger_Bands",
            "stochastic-oscillator(14, 3)",
            "ATR",
        ]);

        error.Should().BeNull();
        requests.Select(request => request.Definition.Id).Should().Equal("bbands", "stoch", "atr");
    }

    [Fact]
    public void Parse_TheSameIndicatorTwice_KeepsOneAndADifferentPeriodApart()
    {
        var (requests, _) = TechnicalIndicatorParser.Parse("sma(50), sma(50), sma(200), sma");

        requests.Select(request => request.Key).Should().Equal("sma(50)", "sma(200)", "sma(20)");
    }

    [Theory]
    [InlineData(
        "vwap",
        "Unknown indicator 'vwap'. The valid ids are sma, ema, wma, hma, vwma, dema, tema, trima, kama, t3, smma, mcginley, linreg, macd, ppo, apo, adx, aroon, vortex, ichimoku, psar, supertrend, chandelier, pivots, fibpivots, camarilla, rsi, stoch, stochrsi, willr, cci, mom, roc, ao, uo, bbp, trix, cmo, dpo, coppock, kst, crsi, bop, tsi, fisher, bbands, keltner, donchian, envelopes, atr, natr, tr, stddev, hv, chop, mass, obv, adl, pvt, cho, mfi, cmf, rvol, force, eom, vo."
    )]
    [InlineData("sma(1)", "sma period must be between 2 and 400.")]
    [InlineData("sma(20.5)", "sma period must be a whole number.")]
    [InlineData("sma(abc)", "sma period must be a number; 'abc' is not.")]
    [InlineData("sma(20, 3)", "sma takes 1 parameter: period (2 to 400, default 20).")]
    [InlineData(
        "rsi(length=9)",
        "rsi has no parameter 'length'; its parameters are period (2 to 100, default 14)."
    )]
    [InlineData("obv(5)", "obv takes no parameters.")]
    [InlineData("macd(26,12)", "macd fastPeriod must be below slowPeriod.")]
    [InlineData("ao(34,5)", "ao fastPeriod must be below slowPeriod.")]
    [InlineData("kama(10,3,2)", "kama fastPeriod must be below slowPeriod.")]
    [InlineData("ppo(26,12)", "ppo fastPeriod must be below slowPeriod.")]
    [InlineData("apo(26,12)", "apo fastPeriod must be below slowPeriod.")]
    [InlineData("cho(10,3)", "cho fastPeriod must be below slowPeriod.")]
    [InlineData("vo(10,5)", "vo fastPeriod must be below slowPeriod.")]
    [InlineData(
        "uo(7,28,14)",
        "uo fastPeriod must be below middlePeriod, and middlePeriod below slowPeriod."
    )]
    [InlineData("psar(0.3,0.02,0.2)", "psar start and increment must not exceed maximum.")]
    [InlineData("sma(20", "An indicator list is missing a closing parenthesis.")]
    [InlineData("sma((20))", "Parentheses cannot nest in an indicator list.")]
    [InlineData(
        " , ",
        "No indicators given. Pass ids such as rsi, sma(50) or macd; the valid ids are sma, ema, wma, hma, vwma, dema, tema, trima, kama, t3, smma, mcginley, linreg, macd, ppo, apo, adx, aroon, vortex, ichimoku, psar, supertrend, chandelier, pivots, fibpivots, camarilla, rsi, stoch, stochrsi, willr, cci, mom, roc, ao, uo, bbp, trix, cmo, dpo, coppock, kst, crsi, bop, tsi, fisher, bbands, keltner, donchian, envelopes, atr, natr, tr, stddev, hv, chop, mass, obv, adl, pvt, cho, mfi, cmf, rvol, force, eom, vo."
    )]
    public void Parse_AnInvalidList_ExplainsWhatToFix(string text, string expected)
    {
        var (requests, error) = TechnicalIndicatorParser.Parse(text);

        requests.Should().BeEmpty();
        error.Should().Be(expected);
    }

    [Fact]
    public void Parse_MoreThanTenIndicators_IsRefused()
    {
        var text = string.Join(",", Enumerable.Range(2, 11).Select(period => $"sma({period})"));

        TechnicalIndicatorParser
            .Parse(text)
            .Error.Should()
            .Be("At most 10 indicators fit one call; 11 were given.");
    }

    [Fact]
    public void Parse_MoreThanSixteenColumns_IsRefused()
    {
        // Bollinger Bands print five columns each.
        var (_, error) = TechnicalIndicatorParser.Parse(
            "bbands(10), bbands(20), bbands(30), bbands(40)"
        );

        error
            .Should()
            .Be(
                "These indicators print 20 columns; at most 16 fit one call. Split them across two calls."
            );
    }
}
