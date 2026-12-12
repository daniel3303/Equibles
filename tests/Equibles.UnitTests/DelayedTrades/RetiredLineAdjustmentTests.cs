using Equibles.DelayedTrades.BusinessLogic.RetiredLines;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Gpw.SessionResults;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: a retired line's adjusted closes are on the basis of its last session. A session whose reference price
/// (close / (1 + change / 100)) differs from the previous close beyond the venue's rounding is an adjustment event and
/// scales every earlier close by reference / previous close; sessions without trades stay in the chain.
/// </summary>
public class RetiredLineAdjustmentTests
{
    private static List<InstrumentSessionRow> Alumetal() =>
        GpwSessionArchiveParser.ReadInstrument(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "EquityMarkets",
                    "Gpw",
                    "archive.instrument.ALUMETAL.excerpt.html"
                )
            ),
            "ALUMETAL"
        );

    private static InstrumentSessionRow Session(int day, decimal close, decimal change) =>
        new(
            new DateOnly(2018, 1, day),
            new SessionResultRow("PLALMTL00023", "PLN", close, close, close, close, change, 100, 1)
        );

    [Fact]
    public void Read_TheExDividendSession_ScalesEveryEarlierClose()
    {
        var rows = Alumetal();

        var (adjusted, events) = RetiredLineAdjustment.Read(rows);

        // 26-04-2023 closed at 79.30, up 4.48% on a reference of 75.90, while 25-04 closed at 86.40: the dividend.
        events.Should().Contain(new DateOnly(2023, 4, 26));
        // The excerpt keeps 2014's first sessions and resumes in 2023; that cut reads as one more step.
        events.Should().Equal(new DateOnly(2023, 4, 18), new DateOnly(2023, 4, 26));
        var dividend = 79.30m / 1.0448m / 86.40m;
        adjusted[new DateOnly(2023, 4, 25)]
            .Should()
            .Be(Math.Round(86.40m * dividend, 4, MidpointRounding.AwayFromZero));
        adjusted[new DateOnly(2023, 4, 26)].Should().Be(79.30m);
        adjusted[new DateOnly(2023, 11, 27)].Should().Be(81.30m, "the last session is the basis");
        var cut = 84.00m / (1m - 0.0036m) / rows[2].Result.Close;
        adjusted[new DateOnly(2014, 7, 17)]
            .Should()
            .Be(Math.Round(35.10m * (dividend * cut), 4, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void Read_SessionsWithoutTradesCarryingTheClose_AreNoEvent()
    {
        var (adjusted, events) = RetiredLineAdjustment.Read(Alumetal());

        events.Should().NotContain(date => date >= new DateOnly(2023, 5, 1));
        adjusted[new DateOnly(2023, 8, 3)].Should().Be(81.30m);
        adjusted[new DateOnly(2023, 5, 12)].Should().Be(81.30m);
    }

    [Fact]
    public void Read_AReferenceWithinTheVenuesRounding_IsNoEvent()
    {
        // 03-01-2018: 55.40, up 2.59% on a reference of 54.00, while the previous session closed at 53.95.
        var rows = new List<InstrumentSessionRow>
        {
            Session(2, 53.95m, 0.84m),
            Session(3, 55.40m, 2.59m),
        };

        var (adjusted, events) = RetiredLineAdjustment.Read(rows);

        events.Should().BeEmpty();
        adjusted[new DateOnly(2018, 1, 2)].Should().Be(53.95m);
    }
}
