using Equibles.CommonStocks.Data.Helpers;

namespace Equibles.UnitTests.CommonStocks;

public class UsListingDaysTests
{
    private static readonly UsListingDays Closed = new(null, new DateOnly(2009, 3, 2));
    private static readonly UsListingDays Current = new(new DateOnly(2020, 1, 2), null);

    // The day before, on and after each bound, and one no line held.
    private static readonly DateOnly[] Days =
    [
        new(2009, 3, 2),
        new(2009, 3, 3),
        new(2015, 6, 1),
        new(2020, 1, 1),
        new(2020, 1, 2),
    ];

    [Fact]
    public void Own_KeepsTheListingsDaysBothEndsIncluded()
    {
        Read(Closed).Should().Equal(Days[0]);
        Read(Current).Should().Equal(Days[4]);
        Read(UsListingDays.Open).Should().Equal(Days);
    }

    [Fact]
    public void OwnAlone_LeavesOutADayASiblingCouldHaveHeld()
    {
        ReadAlone(Current with { Siblings = [Closed] }).Should().Equal(Days[4]);
        ReadAlone(UsListingDays.Open with { Siblings = [Closed, Current] })
            .Should()
            .Equal(Days[1], Days[2], Days[3]);
        // A sibling of no known date could have held any day.
        ReadAlone(Current with { Siblings = [UsListingDays.Open] }).Should().BeEmpty();
        // A sibling with both ends leaves the days on either side.
        ReadAlone(
                UsListingDays.Open with
                {
                    Siblings = [new(new DateOnly(2009, 3, 3), new DateOnly(2020, 1, 1))],
                }
            )
            .Should()
            .Equal(Days[0], Days[4]);
    }

    private static List<DateOnly> Read(UsListingDays days)
    {
        var rows = days.Own(Days.AsQueryable(), day => day).ToList();
        rows.Should().Equal(Days.Where(days.Holds), "the query and the test of one day agree");
        return rows;
    }

    private static List<DateOnly> ReadAlone(UsListingDays days)
    {
        var rows = days.OwnAlone(Days.AsQueryable(), day => day).ToList();
        rows.Should().Equal(Days.Where(days.HoldsAlone));
        return rows;
    }
}
