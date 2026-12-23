namespace Equibles.IntegrationTests.Worker;

// Every read moves the clock on by a millisecond, so no two stamps are equal.
internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now = _now.AddMilliseconds(1);
}
