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
    [InlineData("chop(5)", 0, 100)]
    [InlineData("adx", 0, 100)]
    [InlineData("adx(5)", 0, 100)]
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

    // The day before the last trades only at 100 and closes 0.9 beyond it, where the last day trades. Measured from that
    // close the last day has no range, though its high and low moved by 0.9.
    [Theory]
    [InlineData(1, 100, 0)]
    [InlineData(-1, 0, 100)]
    public void Compute_MoveToAPublishedCloseWhileWarmingUp_IsMeasuredFromTheTradedPrice(
        int direction,
        double plus,
        double minus
    )
    {
        var sessions = Days(
            Enumerable
                .Repeat(Flat(100m - direction * 0.1m), 13)
                .Append(Flat(100m, 100m + direction * 0.9m))
                .Append(Flat(100m + direction * 0.9m))
        );

        Last("adx", sessions).Take(2).Should().Equal((decimal)plus, (decimal)minus);
        Last("vortex", sessions).Should().Equal(1m, 1m);
        // Straight there, the shortest way across the window's range: the least choppy reading there is.
        Last("chop", sessions).Should().Equal(0m);
        // The true range and ATR still count from the close as stated: nothing on the last day, 0.1 the day before.
        Last("tr", sessions).Should().Equal(0m);
        Last("atr", sessions).Single().Should().BeApproximately(0.1m * 13 / 14 / 14, 0.0001m);
    }

    // The same two days after twenty with a range and no move: 0.9 of the last day against 0.1 on each of the others.
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void Compute_MoveToAPublishedCloseAfterTheWarmUp_IsNotDropped(int direction)
    {
        var quiet = direction > 0 ? (99.9m, 100m, 99.9m, 99.9m) : (100.1m, 100.1m, 100m, 100.1m);
        var sessions = Days(
            Enumerable
                .Repeat(quiet, 20)
                .Append(Flat(100m, 100m + direction * 0.9m))
                .Append(Flat(100m + direction * 0.9m))
        );

        var reading = Last("adx", sessions);

        reading[direction > 0 ? 0 : 1].Should().Be(40.9091m);
        reading[direction > 0 ? 1 : 0].Should().Be(0m);
        Last("chop", sessions).Should().Equal(29.8765m);
    }

    // Trades that stay at one price have no range, however far beside them each day closes: +DI and -DI hold where they
    // were, and a window of such days has nothing to divide by.
    [Fact]
    public void Compute_ClosesBesideAPriceThatStandsStill_AddNoRange()
    {
        var moving = Enumerable.Range(0, 20).Select(day => Flat(99m + day * 0.05m)).ToList();
        var still = Enumerable
            .Range(0, 20)
            .Select(day => Flat(99.95m, day % 2 == 0 ? 100.5m : 99.5m))
            .ToList();
        var before = Last("adx", Days(moving));

        var after = Days(moving.Concat(still));

        before.Take(2).Should().Equal(100m, 0m);
        Last("adx", after).Take(2).Should().Equal(before.Take(2));
        Last("vortex", after).Should().OnlyContain(value => value == null);
        Last("chop", after).Should().OnlyContain(value => value == null);
    }

    // Two recorded sessions: every trade at 17.05 with the close published at 17.14, then every trade at 17.14.
    [Fact]
    public void Compute_RecordedMoveToThePublishedClose_CountsAsAMove()
    {
        var quiet = Enumerable.Repeat((17.05m, 17.05m, 17.05m, 17.05m), 13);
        var sessions = Days(quiet.Append(Flat(17.05m, 17.14m)).Append(Flat(17.14m)));

        Last("adx", sessions).Take(2).Should().Equal(100m, 0m);
        Last("vortex", sessions).Should().Equal(1m, 1m);
        Last("chop", sessions).Should().Equal(0m);
    }

    // The recorded sessions with every close moved inside its own day are ordinary bars. These studies read them alike,
    // and on ordinary bars they read the plain true range.
    [Fact]
    public void Compute_RecordedSessions_ReadAsTheirInRangeSelvesAndThoseFromThePlainTrueRange()
    {
        var ordinary = Sessions
            .Select(day => day with { Close = Math.Clamp(day.Close, day.Low, day.High) })
            .ToList();
        ordinary.Should().NotEqual(Sessions);
        foreach (var indicator in new[] { "adx", "vortex", "chop" })
        {
            var expected = Compute(indicator, ordinary).SelectMany(line => line);
            Compute(indicator, Sessions).SelectMany(line => line).Should().Equal(expected);
        }

        var range = Compute("tr", ordinary)[0];
        var chop = Compute("chop", ordinary)[0];
        var vortex = Compute("vortex", ordinary)[0];
        for (var i = 14; i < ordinary.Count; i++)
        {
            var window = ordinary.Skip(i - 13).Take(14).ToList();
            var travelled = range.Skip(i - 13).Take(14).Sum().Value;
            var width = window.Max(day => day.High) - window.Min(day => day.Low);
            var up = window.Select((day, j) => Math.Abs(day.High - ordinary[i - 14 + j].Low)).Sum();
            var reading = 100 * Math.Log((double)(travelled / width)) / Math.Log(14);
            chop[i].Should().BeApproximately((decimal)Math.Min(100, reading), 0.0001m);
            vortex[i].Should().BeApproximately(up / travelled, 0.0001m);
        }
    }

    private static (decimal Open, decimal High, decimal Low, decimal Close) Flat(
        decimal price,
        decimal? close = null
    ) => (price, price, price, close ?? price);

    private static List<Session> Days(
        IEnumerable<(decimal Open, decimal High, decimal Low, decimal Close)> days
    ) =>
        days.Select(
                (day, i) =>
                    new Session(
                        new DateOnly(2026, 1, 1).AddDays(i),
                        day.Open,
                        day.High,
                        day.Low,
                        day.Close,
                        100
                    )
            )
            .ToList();

    private static List<decimal?> Last(string indicator, IReadOnlyList<Session> sessions) =>
        Compute(indicator, sessions).Select(line => line[^1]).ToList();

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
                sessions.Select(session => (decimal?)session.Open).ToList(),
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
