using Equibles.Integrations.Common.RateLimiter;
using Microsoft.Extensions.Time.Testing;

namespace Equibles.UnitTests.Integrations;

public class RateLimiterReservedShareTests
{
    [Theory]
    // Nobody else is waiting: either class may use the whole window.
    [InlineData(true, 39, 0, false, true)]
    [InlineData(false, 0, 39, false, true)]
    // Background callers are waiting: urgent stops at the window minus the reserve.
    [InlineData(true, 27, 0, true, true)]
    [InlineData(true, 28, 0, true, false)]
    // Urgent callers are waiting: background keeps only its reserve.
    [InlineData(false, 20, 11, true, true)]
    [InlineData(false, 20, 12, true, false)]
    public void ASlotGoesToTheClassStillInsideItsShare(
        bool urgent,
        int urgentInWindow,
        int backgroundInWindow,
        bool otherClassWaiting,
        bool expected
    )
    {
        RateLimiter
            .MayTake(urgent, urgentInWindow, backgroundInWindow, otherClassWaiting, 40, 12)
            .Should()
            .Be(expected);
    }

    [Fact]
    public async Task BackgroundCallersKeepTheirReserveWhileUrgentOnesQueue()
    {
        var clock = new FakeTimeProvider();
        var window = TimeSpan.FromSeconds(1);
        var limiter = new RateLimiter(
            clock,
            maxRequests: 3,
            timeWindow: window,
            backgroundReserve: 1
        );
        for (var index = 0; index < 3; index++)
            await limiter.WaitAsync(urgent: true);

        var background = new ManualTaskScheduler();
        var urgent = new ManualTaskScheduler();
        var backgroundWait = background.Start(() => limiter.WaitAsync(urgent: false));
        var urgentWaits = Enumerable
            .Range(0, 3)
            .Select(_ => urgent.Start(() => limiter.WaitAsync(urgent: true)))
            .ToArray();

        // Urgent callers wake first, so the background caller can get a slot only if the
        // limiter holds back the reserve.
        clock.Advance(window);
        urgent.RunReady();
        urgentWaits.Count(task => task.IsCompletedSuccessfully).Should().Be(2);

        background.RunReady();
        backgroundWait.IsCompletedSuccessfully.Should().BeTrue();

        clock.Advance(window);
        urgent.RunReady();
        urgentWaits.Should().OnlyContain(task => task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task WithoutAReserveABackgroundCallerWaitsBehindEveryUrgentOne()
    {
        var clock = new FakeTimeProvider();
        var window = TimeSpan.FromSeconds(1);
        var limiter = new RateLimiter(clock, maxRequests: 1, timeWindow: window);
        await limiter.WaitAsync(urgent: true);

        var background = new ManualTaskScheduler();
        var urgent = new ManualTaskScheduler();
        var backgroundWait = background.Start(() => limiter.WaitAsync(urgent: false));
        var firstUrgent = urgent.Start(() => limiter.WaitAsync(urgent: true));
        var secondUrgent = urgent.Start(() => limiter.WaitAsync(urgent: true));

        clock.Advance(window);
        background.RunReady();
        backgroundWait.IsCompleted.Should().BeFalse();
        urgent.RunReady();
        new[] { firstUrgent, secondUrgent }
            .Count(task => task.IsCompletedSuccessfully)
            .Should()
            .Be(1);

        clock.Advance(window);
        background.RunReady();
        backgroundWait.IsCompleted.Should().BeFalse();
        urgent.RunReady();
        firstUrgent.IsCompletedSuccessfully.Should().BeTrue();
        secondUrgent.IsCompletedSuccessfully.Should().BeTrue();

        clock.Advance(window);
        background.RunReady();
        backgroundWait.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public void AReserveThatLeavesUrgentCallersNothingIsRejected()
    {
        var act = () => new RateLimiter(maxRequests: 5, backgroundReserve: 5);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
