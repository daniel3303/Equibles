using Equibles.Worker;

namespace Equibles.Finra.HostedService.Configuration;

public class FinraScraperOptions : ScraperOptions
{
    /// <summary>Capture and retain authenticated OTC Daily List evidence.</summary>
    public bool DailyListEnabled { get; set; }

    /// <summary>Exact symbols to check when an atomic connected-history source is configured.</summary>
    public string[] DailyListConnectedSymbols { get; set; } = [];

    /// <summary>
    /// Maximum previously-unfinished daily short-volume files to reconcile per worker cycle.
    /// Recent files are visited first, so live coverage stays current while history fills in.
    /// </summary>
    public int ShortVolumeBackfillDatesPerCycle { get; set; } = 100;

    /// <summary>
    /// Number of most recent trading sessions whose newly owed per-listing daily short-volume
    /// history drains immediately on idle cycles without waiting for deep-history coalescing.
    /// </summary>
    public int OwedRecentSessions { get; set; } = 45;

    /// <summary>
    /// Days to coalesce older per-listing owed daily short-volume history before running a
    /// combined deep sweep across all owed listings.
    /// </summary>
    public int OwedHistoryCoalesceDays { get; set; } = 7;

    /// <summary>
    /// When true (default), the worker also fills in the daily short volume of US listings that have
    /// since been delisted, after the current imports are done.
    /// </summary>
    public bool RetiredShortVolumeBackfillEnabled { get; set; } = true;

    /// <summary>Maximum past dates the retired-listing backfill reads per worker cycle, newest first.</summary>
    public int RetiredShortVolumeBackfillDatesPerCycle { get; set; } = 50;

    /// <summary>
    /// The retired-listing backfill covers only listings delisted before this date. The date is fixed
    /// because each past date is complete for an exact set of listings: a moving one would add every new
    /// delisting to years of finished dates and have them all read again.
    /// </summary>
    public DateOnly RetiredShortVolumeDelistedBefore { get; set; } = new(2026, 11, 1);

    /// <summary>
    /// When true (default), the worker minute-polls for the daily short-volume file during
    /// the post-close ET window on NYSE trading days so it syncs the moment FINRA publishes
    /// it, instead of waiting the full <see cref="ScraperOptions.SleepIntervalHours"/> cycle.
    /// Set false to fall back to the plain fixed-interval cycle.
    /// </summary>
    public bool EveningPollEnabled { get; set; } = true;

    /// <summary>
    /// When true (default), the worker also minute-polls for the semi-monthly short INTEREST
    /// file during the same post-close window, on the ~24 days a year FINRA's reporting
    /// calendar publishes one (see <c>ShortInterestCalendar</c>). Polling stops as soon as that
    /// cycle's settlement date is stored. Requires <see cref="EveningPollEnabled"/>.
    /// </summary>
    public bool ShortInterestPublicationPollEnabled { get; set; } = true;

    /// <summary>
    /// How often to re-check for a file while inside the post-close poll window. Governs both
    /// the daily short-volume poll and the publication-day short-interest poll.
    /// </summary>
    public int ShortVolumePollIntervalMinutes { get; set; } = 1;

    /// <summary>Poll-window start, ET hour (16 = 16:00, regular market close).</summary>
    public int WindowStartHourEt { get; set; } = 16;

    /// <summary>
    /// Poll-window end, ET hour (22 = 22:00). If the file still hasn't published by this
    /// hour the minute-poll stops for the day; the next idle cycle's import still backfills it.
    /// </summary>
    public int WindowEndHourEt { get; set; } = 22;
}
