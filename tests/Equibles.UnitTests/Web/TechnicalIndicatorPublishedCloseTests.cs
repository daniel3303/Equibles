using System.Globalization;
using Equibles.Prices.Repositories;
using Equibles.Prices.Repositories.Technicals;

namespace Equibles.UnitTests.Web;

// Ninety recorded sessions of a thinly traded fund, 77 of which close just outside the prices traded that day: the
// exchange's closing price is not a trade there. An indicator that places the close in a range keeps its bounds.
public class TechnicalIndicatorPublishedCloseTests
{
    private static readonly List<Session> Sessions = Load();

    [Theory]
    [InlineData("stoch", 0, 100)]
    [InlineData("willr", -100, 0)]
    [InlineData("uo", 0, 100)]
    [InlineData("bop", -1, 1)]
    [InlineData("cmf", -1, 1)]
    [InlineData("mfi", 0, 100)]
    [InlineData("chop", 0, 100)]
    [InlineData("rsi", 0, 100)]
    [InlineData("stochrsi", 0, 100)]
    [InlineData("aroon", -100, 100)]
    public void Compute_ClosesOutsideTheRange_StaysInsideTheIndicatorsBounds(
        string indicator,
        double lowest,
        double highest
    )
    {
        var values = Compute(indicator, Sessions)
            .SelectMany(line => line)
            .OfType<decimal>()
            .ToList();

        values.Should().NotBeEmpty();
        values.Should().OnlyContain(value => value >= (decimal)lowest && value <= (decimal)highest);
    }

    [Fact]
    public void ComputeStochastic_CloseOutsideTheWindow_CountsAsAtItsNearerEnd()
    {
        // Two flat single-price days: the window's range is 13.70 to 13.782 and the last close lies above it.
        var (k, _) = TechnicalIndicatorService.ComputeStochastic(
            [13.70m, 13.782m],
            [13.70m, 13.782m],
            [13.70m, 13.802m],
            2,
            1
        );

        k[^1].Should().Be(100m);
    }

    // Closes that alternate either side of one narrow traded range move further than the range holds, day after day.
    [Fact]
    public void Compute_ChoppinessOfClosesEitherSideOfTheRange_StopsAtItsBound()
    {
        var sessions = Enumerable
            .Range(0, 30)
            .Select(day => new Session(
                new DateOnly(2026, 1, 1).AddDays(day),
                9.95m,
                10m,
                9.9m,
                day % 2 == 0 ? 10.09m : 9.81m,
                100
            ))
            .ToList();

        Compute("chop", sessions)[0][^1].Should().Be(100m);
    }

    // A day of one traded price has no range to place a close in, whichever side the published close lies on.
    [Theory]
    [InlineData("bop")]
    [InlineData("adl")]
    public void Compute_CloseBesideASingleTradedPrice_AddsNothing(string indicator)
    {
        var day = new Session(
            new DateOnly(2026, 12, 23),
            13.782m,
            13.782m,
            13.782m,
            13.802m,
            1_090
        );

        Compute(indicator, [day])[0][0].Should().Be(0m);
    }

    private static IReadOnlyList<IReadOnlyList<decimal?>> Compute(
        string indicator,
        IReadOnlyList<Session> sessions
    )
    {
        var (requests, error) = TechnicalIndicatorParser.Parse(indicator);
        error.Should().BeNull();
        var request = requests.Single();
        return request.Definition.Compute(
            new TechnicalIndicatorInput(
                sessions.Select(session => session.Open).ToList(),
                sessions.Select(session => session.High).ToList(),
                sessions.Select(session => session.Low).ToList(),
                sessions.Select(session => session.Close).ToList(),
                sessions.Select(session => session.Volume).ToList()
            ),
            request.Arguments
        );
    }

    private static List<Session> Load() =>
        File.ReadLines(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "TechnicalIndicators",
                    "published-closes.csv"
                )
            )
            .Skip(1)
            .Select(line => line.Split(','))
            .Select(cells => new Session(
                DateOnly.Parse(cells[0], CultureInfo.InvariantCulture),
                Price(cells[1]),
                Price(cells[2]),
                Price(cells[3]),
                Price(cells[4]),
                long.Parse(cells[5], CultureInfo.InvariantCulture)
            ))
            .ToList();

    private static decimal Price(string cell) => decimal.Parse(cell, CultureInfo.InvariantCulture);

    private sealed record Session(
        DateOnly Date,
        decimal Open,
        decimal High,
        decimal Low,
        decimal Close,
        long Volume
    );
}
