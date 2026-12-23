using Equibles.Holdings.BusinessLogic;

namespace Equibles.UnitTests.Holdings;

public class BacktestListingClosesTests
{
    private static readonly DateOnly FirstDay = new(2024, 3, 1);

    [Fact]
    public void PriceOn_SymbolLeftAndTakenAgain_ReadsBothRunsAsOneSeries()
    {
        var closes = BacktestListingCloses.Create(
            [Segment((0, 10m), (1, 11m)), Segment((8, 20m), (9, 21m))],
            Day(30),
            splitDates: []
        );

        PricesOf(closes, 0, 1, 7, 8, 9, 30).Should().Equal(10m, 11m, 11m, 20m, 21m, 21m);
    }

    [Fact]
    public void Create_TwoListingsPricedOnTheLastDay_CountsTheLaterOneAndNothingAfterIt()
    {
        // The cache holds closes after this window's end, read for a request with a later one.
        var closes = BacktestListingCloses.Create(
            [
                Segment((0, 10m), (5, 11m), (6, 12m), (7, 13m)),
                Segment((5, 50m), (6, 60m), (7, 70m)),
            ],
            Day(5),
            splitDates: []
        );

        PricesOf(closes, 0, 4, 5, 6, 7, 30).Should().Equal(10m, 10m, 50m, 50m, 50m, 50m);
    }

    [Fact]
    public void PriceOn_EarlierDayThanTheLastOneAsked_AnswersForThatDay()
    {
        var closes = BacktestListingCloses.Create(
            [Segment((0, 10m), (1, 11m), (2, 12m), (3, 13m), (6, 16m))],
            Day(30),
            splitDates: []
        );

        PricesOf(closes, 6, 1, 0, -1, 3, 2, 5, 6)
            .Should()
            .Equal(16m, 11m, 10m, null, 13m, 12m, 13m, 16m);
    }

    [Fact]
    public void Create_NoCloseUpToTheEnd_IsNoSeries()
    {
        BacktestListingCloses.Create([Segment((9, 10m))], Day(8), splitDates: []).Should().BeNull();
    }

    private static List<decimal?> PricesOf(BacktestListingCloses closes, params int[] days) =>
        days.Select(day => closes.PriceOn(Day(day))).ToList();

    private static CachedSeriesSegment Segment(params (int Day, decimal Close)[] closes) =>
        new(
            "GOOD",
            closes.Select(close => Day(close.Day)).ToArray(),
            closes.Select(close => close.Close).ToArray()
        );

    private static DateOnly Day(int offset) => FirstDay.AddDays(offset);
}
