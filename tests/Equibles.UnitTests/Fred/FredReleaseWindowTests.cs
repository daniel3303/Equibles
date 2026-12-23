using Equibles.Fred.HostedService.Services;

namespace Equibles.UnitTests.Fred;

public class FredReleaseWindowTests
{
    private static DateTimeOffset Utc(int month, int day, int hour, int minute) =>
        new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    // 08:25 to 18:00 Eastern is 13:25 to 23:00 UTC in standard time and 12:25 to 22:00 UTC in
    // daylight time; 2026's switch days are 8 March and 1 November.
    [Theory]
    [InlineData(1, 9, 13, 23)]
    [InlineData(3, 6, 13, 23)]
    [InlineData(3, 9, 12, 22)]
    [InlineData(7, 2, 12, 22)]
    [InlineData(10, 30, 12, 22)]
    [InlineData(11, 2, 13, 23)]
    public void OpensAtAndClosesAt_FollowEasternTimeAcrossDaylightSaving(
        int month,
        int day,
        int opensUtcHour,
        int closesUtcHour
    )
    {
        var releaseDay = new DateOnly(2026, month, day);

        FredReleaseWindow.OpensAt(releaseDay).Should().Be(Utc(month, day, opensUtcHour, 25));
        FredReleaseWindow.ClosesAt(releaseDay).Should().Be(Utc(month, day, closesUtcHour, 0));
    }

    [Fact]
    public void NextCheck_BeforeTheWindowOfAReleaseDay_IsTheWindowOpening()
    {
        var next = FredReleaseWindow.NextCheck(Utc(12, 4, 11, 0), [new DateOnly(2026, 12, 4)]);

        next.Should().Be(Utc(12, 4, 13, 25));
    }

    [Fact]
    public void NextCheck_InsideTheWindow_IsNow()
    {
        var next = FredReleaseWindow.NextCheck(Utc(7, 2, 12, 40), [new DateOnly(2026, 7, 2)]);

        next.Should().Be(Utc(7, 2, 12, 40));
    }

    [Fact]
    public void NextCheck_AfterTheWindowClosed_IsTheNextReleaseDaysOpening()
    {
        var next = FredReleaseWindow.NextCheck(
            Utc(12, 10, 23, 0),
            [new DateOnly(2026, 12, 11), new DateOnly(2026, 12, 10)]
        );

        next.Should().Be(Utc(12, 11, 13, 25));
    }

    [Fact]
    public void NextCheck_NoReleaseDayWithWindowLeft_IsNull()
    {
        FredReleaseWindow
            .NextCheck(Utc(12, 10, 23, 0), [new DateOnly(2026, 12, 10)])
            .Should()
            .BeNull();
        FredReleaseWindow.NextCheck(Utc(12, 10, 9, 0), []).Should().BeNull();
    }
}
