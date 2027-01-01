using System.Diagnostics.Metrics;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>Observe only the reason totals emitted during one controlled processing run.</summary>
internal sealed class TitleDeferralCounts : IDisposable
{
    private readonly MeterListener _listener = new();
    public Dictionary<string, long> Counts { get; } = [];

    public TitleDeferralCounts(string instrumentName)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == instrumentName)
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>(
            (_, count, tags, _) =>
            {
                var tag = tags.ToArray().Single();
                tag.Key.Should().Be("reason");
                var reason = (string)tag.Value;
                Counts[reason] = Counts.GetValueOrDefault(reason) + count;
            }
        );
        _listener.Start();
    }

    public void Dispose() => _listener.Dispose();
}
