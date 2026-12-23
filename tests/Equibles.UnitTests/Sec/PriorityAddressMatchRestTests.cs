using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

public class PriorityAddressMatchRestTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Due_OnTheFirstCycle()
    {
        new PriorityAddressMatchRest(new Clock(Start)).Due.Should().BeTrue();
    }

    [Fact]
    public void Asked_ACycleThatSelectedNothing_RestsTheMatchForTheRestPeriod()
    {
        var clock = new Clock(Start);
        var rest = new PriorityAddressMatchRest(clock);

        rest.Asked(prioritiesSelected: 0);

        rest.Due.Should().BeFalse();
        clock.Now = Start + PriorityAddressMatchRest.Rest - TimeSpan.FromSeconds(1);
        rest.Due.Should().BeFalse();
        clock.Now = Start + PriorityAddressMatchRest.Rest;
        rest.Due.Should().BeTrue();
    }

    // The accession may name another copy, found only once this one is rebuilt.
    [Fact]
    public void Asked_ACycleThatSelectedAFiling_LeavesTheMatchDue()
    {
        var rest = new PriorityAddressMatchRest(new Clock(Start));

        rest.Asked(prioritiesSelected: 1);

        rest.Due.Should().BeTrue();
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
