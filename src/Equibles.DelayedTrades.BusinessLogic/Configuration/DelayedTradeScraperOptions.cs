namespace Equibles.DelayedTrades.BusinessLogic.Configuration;

// Section `DelayedTradeScraper`; every interval is in the market's own local time unless it says UTC.
public class DelayedTradeScraperOptions
{
    /// <summary>How often the worker checks every market for due work.</summary>
    public int ControlIntervalMinutes { get; set; } = 1;

    /// <summary>Cadence of the current-session poll inside the intraday window.</summary>
    public int IntradayPollMinutes { get; set; } = 15;

    /// <summary>The intraday window opens this long before the session opens.</summary>
    public int PreOpenMinutes { get; set; } = 5;

    /// <summary>The intraday window closes this long after the closing auction ends.</summary>
    public int PostAuctionMinutes { get; set; } = 30;

    /// <summary>Local time from which the previous session's file is expected to carry the last session.</summary>
    public TimeOnly SettleWindowStart { get; set; } = new(0, 30);

    /// <summary>Cadence of settle attempts while the last completed session is not yet marked.</summary>
    public int SettlePollMinutes { get; set; } = 60;

    /// <summary>The daily re-derivation of the previous session runs this long after the open; zero disables it.</summary>
    public int RecheckMinutesAfterOpen { get; set; } = 180;

    /// <summary>A print published closer to the fetch than this is dropped before any figure is derived.</summary>
    public int PublicationDelayMinutes { get; set; } = 15;

    /// <summary>Capture ledger rows older than this are pruned.</summary>
    public int CaptureRetentionDays { get; set; } = 90;

    /// <summary>Count a repeated trade identifier once; off by default because it holds every identifier of a session in memory.</summary>
    public bool DetectDuplicateTradeIds { get; set; }

    /// <summary>Cadence of the intraday poll for a venue that publishes each session as many parts, one a minute.</summary>
    public int PartPollMinutes { get; set; } = 2;

    /// <summary>A venue publishing parts is polled from this long before the open, so the night's parts are read before the first trade.</summary>
    public int PartLeadMinutes { get; set; } = 120;

    /// <summary>The most parts one intraday poll reads; a longer backlog is read over the next polls.</summary>
    public int MaxPartsPerPoll { get; set; } = 60;

    /// <summary>Parts read this far past the closing auction's end complete the session; Xetra's trade-at-close prints at the closing price for ten minutes after its auction.</summary>
    public int PartCompletionMinutes { get; set; } = 10;

    /// <summary>Polls in which a part fails while the part after it reads, before the intraday read gives the part up; the settle still reads the session whole or not at all.</summary>
    public int MaxPartAttempts { get; set; } = 3;

    /// <summary>Where the parts read intraday are kept until their session settles, closing-session files until they expire and settled files until every session sink took them; the system temp directory when unset. Only a directory that outlives the process's container lets a restart recover from it.</summary>
    public string PartCacheDirectory { get; set; }

    /// <summary>How many days closing-session files, and settled files a session sink still lacks, are kept on disk and owed sessions are looked back over.</summary>
    public int ClosingSessionRetentionDays { get; set; } = 10;

    /// <summary>Cadence of the session-results repair of a market whose catalog entry names a session-results source.</summary>
    public int SessionResultsPassMinutes { get; set; } = 15;

    /// <summary>A session is compared with the venue's results this many days after its date, so the daily price feed's own later answers come first.</summary>
    public int SessionResultsSettleDays { get; set; } = 3;

    /// <summary>How far back the session-results repair reaches, in days before the local date.</summary>
    public int SessionResultsHorizonDays { get; set; } = 120;

    /// <summary>The most session dates one repair pass asks for, oldest first; zero disables the repair.</summary>
    public int SessionResultsSessionsPerPass { get; set; } = 10;

    /// <summary>Pause between two session-results requests of one pass.</summary>
    public int SessionResultsRequestDelaySeconds { get; set; } = 5;

    /// <summary>Cadence of the retired-line pass of a market whose catalog entry names a retired-line source.</summary>
    public int RetiredLinesPassMinutes { get; set; } = 60;

    /// <summary>The most retired lines one pass reads (each costs a session table or a few, one history page and one GLEIF lookup); zero disables the pass.</summary>
    public int RetiredLinesPerPass { get; set; } = 4;

    /// <summary>Pause between two venue requests of one retired-line pass.</summary>
    public int RetiredLinesRequestDelaySeconds { get; set; } = 5;

    /// <summary>How many days before its termination date a retired line's last session table is looked for, to read the venue's short name.</summary>
    public int RetiredLineNameLookbackDays { get; set; } = 10;
}
