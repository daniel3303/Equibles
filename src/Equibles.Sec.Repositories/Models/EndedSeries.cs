namespace Equibles.Sec.Repositories.Models;

/// <summary>A fund series <see cref="EndedFundSeries"/> holds ended, with the period of its last report.</summary>
public sealed class EndedSeries
{
    public string SeriesId { get; init; }

    /// <summary>The newer of its last portfolio report's period and its last annual report's.</summary>
    public DateOnly LastReportPeriod { get; init; }
}
