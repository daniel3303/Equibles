using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;

namespace Equibles.UnitTests.Prices;

public class VenueSessionCalendarTests
{
    private static readonly DateOnly Friday = new(2026, 11, 6);
    private static readonly DateOnly Sunday = Friday.AddDays(2);
    private static readonly DateOnly Monday = Friday.AddDays(3);

    private static bool Regular(DateOnly date) =>
        EquityTradingWeek.MondayToFriday.Includes(date.DayOfWeek);

    [Fact]
    public void Basis_UncoveredWeek_OnlyAdjacentRegularSessionsCompare()
    {
        var calendar = new VenueSessionCalendar(Regular);
        calendar.Basis(Friday, 10m, Monday, []).Should().Be(10m);
        calendar.Basis(Friday, 10m, Monday.AddDays(1), []).Should().BeNull();
        calendar.Basis(Friday, 10m, Monday, [Filler(Sunday)]).Should().BeNull();
        calendar.Basis(Friday, 10m, Sunday, []).Should().BeNull();
        calendar.Basis(Friday, 10m, Monday, [], Monday).Should().BeNull();
        calendar.Basis(Friday, 0m, Monday, []).Should().BeNull();
    }

    [Fact]
    public void Basis_MarketWithASundayOpen_UsesItsOwnWeek()
    {
        var calendar = new VenueSessionCalendar(date =>
            EquityTradingWeek.SundayToThursday.Includes(date.DayOfWeek)
        );
        var thursday = Friday.AddDays(-1);
        calendar.Basis(thursday, 10m, Sunday, []).Should().Be(10m);
        calendar.Basis(thursday, 10m, Monday, []).Should().BeNull();
    }

    [Fact]
    public void Basis_SpecialSunday_IsASessionEvenIfTheListingHasNoBar()
    {
        var calendar = new VenueSessionCalendar(Regular, day => day == Sunday ? true : null);
        calendar.Basis(Friday, 10m, Monday, []).Should().BeNull();
        calendar.Basis(Friday, 10m, Sunday, []).Should().Be(10m);
        calendar.Basis(Sunday, 10m, Monday, []).Should().Be(10m);
    }

    [Fact]
    public void Basis_LongClosure_RequiresEveryInterveningWeekdayToBeCovered()
    {
        var end = Friday.AddDays(17);
        bool? Stated(DateOnly day) => day > Friday && day < end ? false : null;
        var full = new VenueSessionCalendar(Regular, Stated);
        var partial = new VenueSessionCalendar(Regular, day => day == Monday ? null : Stated(day));
        full.Basis(Friday, 10m, end, [Filler(Monday)]).Should().Be(10m);
        partial.Basis(Friday, 10m, end, []).Should().BeNull();
        full.Basis(Monday, 10m, end, []).Should().BeNull();
    }

    [Fact]
    public void Basis_ClosedDay_RejectsContradictoryPricesAndTrades()
    {
        var calendar = new VenueSessionCalendar(Regular, day => day == Sunday ? false : null);
        var row = Filler(Sunday);
        calendar.Basis(Friday, 10m, Monday, [row]).Should().Be(10m);
        row.High++;
        calendar.Basis(Friday, 10m, Monday, [row]).Should().BeNull();
        row.High--;
        row.Volume++;
        calendar.Basis(Friday, 10m, Monday, [row]).Should().BeNull();
    }

    private static EquityDailyStockPrice Filler(DateOnly day) =>
        new()
        {
            Date = day,
            Open = 10m,
            High = 10m,
            Low = 10m,
            Close = 10m,
            Volume = 0,
        };
}
