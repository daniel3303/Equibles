namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// A ticker an ended series carried: a class ticker of its <c>FundSeries</c> row, which names the
/// issuer owning the series, or one its newest N-CEN report lists, which names only its registrant.
/// </summary>
public sealed class EndedSeriesTicker
{
    public string SeriesId { get; init; }

    /// <summary>As filed; compare it normalized.</summary>
    public string Ticker { get; init; }

    public Guid? EquityIssuerId { get; init; }
    public string RegistrantCik { get; init; }

    /// <summary>The series' last report (<see cref="EndedSeries.LastReportPeriod"/>).</summary>
    public DateOnly LastReport { get; init; }
}
