using Equibles.Sec.HostedService;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The departed filers' pass runs once a UTC day, and an interrupted one waits out its own pause
/// instead of riding the profile queue's thirty-second continuation.
/// </summary>
public class IssuerRegistrantProfileRefreshWorkerDailyPassTests
{
    private static readonly DateTime Noon = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private readonly IssuerRegistrantProfileRefreshWorker.DailyPass _pass = new(
        TimeSpan.FromHours(1)
    );

    [Fact]
    public void CompletedPass_IsDueAgainOnlyOnTheNextDay()
    {
        _pass.IsDue(Noon).Should().BeTrue();

        _pass.Record(completed: true, Noon);

        _pass.IsDue(Noon.AddHours(11)).Should().BeFalse();
        _pass.IsDue(Noon.AddHours(12)).Should().BeTrue();
    }

    [Fact]
    public void InterruptedPass_WaitsOutItsPauseAndThenRunsTheSameDay()
    {
        _pass.Record(completed: false, Noon);

        _pass.IsDue(Noon.AddSeconds(30)).Should().BeFalse();
        _pass.IsDue(Noon.AddMinutes(59)).Should().BeFalse();
        _pass.IsDue(Noon.AddHours(1)).Should().BeTrue();
    }
}
