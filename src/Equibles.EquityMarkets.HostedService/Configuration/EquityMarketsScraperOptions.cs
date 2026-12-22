using Equibles.Worker;

namespace Equibles.EquityMarkets.HostedService.Configuration;

public class EquityMarketsScraperOptions : ScraperOptions
{
    public EquityMarketsScraperOptions() => SleepIntervalHours = 6;

    /// <summary>How often a market's directory is re-captured when no refresh was requested.</summary>
    public int DirectoryRefreshIntervalHours { get; set; } = 24;

    /// <summary>How often the directory worker checks registrations for work.</summary>
    public int DirectoryControlIntervalMinutes { get; set; } = 1;

    /// <summary>How long a market waits after a pass that captured nothing before it is tried again.</summary>
    public int DirectoryRetryIntervalMinutes { get; set; } = 15;

    /// <summary>
    /// Nasdaq Nordic notice pages to read once besides those its feeds name, for notices published before the feeds were
    /// followed: full <c>https://view.news.eu.nasdaq.com/view?id=...&amp;lang=en</c> addresses. Any other host is refused.
    /// </summary>
    public List<string> NordicNoticeAddresses { get; set; } = [];
}
