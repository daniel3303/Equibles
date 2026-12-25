using Equibles.Fred.Data;

namespace Equibles.Fred.HostedService.Ecb;

// One curated ECB interest-rate or government-bond-yield series. Businessweek source keys (FREQ=B) keep 'B' in their
// ECB key and public SeriesId while normalizing stored Frequency to "D" without synthesizing weekend observations.
public sealed record EcbRegisteredInterestRate(
    string Dataflow,
    string SourceKey,
    string SourceFrequency,
    string StoredFrequency,
    string CountryCode,
    string Title
)
{
    public string SeriesId => EuroExchangeRates.SeriesIdPrefix + SourceKey;

    public string SourceUrl => EcbDataPortal.DatasetUrl(Dataflow, SourceKey);
}
