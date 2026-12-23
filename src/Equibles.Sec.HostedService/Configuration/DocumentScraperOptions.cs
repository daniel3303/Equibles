using Equibles.Sec.Data.Models;

namespace Equibles.Sec.HostedService.Configuration;

public class DocumentScraperOptions
{
    // Every form SecForms syncs by default, each original ahead of its amendment. Forms 3/A, 4/A
    // and 5/A supersede their originals' transactions in the insider pipeline.
    public List<DocumentType> DocumentTypesToSync { get; set; } = [.. SecForms.SyncedByDefault];

    // Event-driven discovery replaces the legacy sweep that re-fetched every
    // company's submissions JSON every cycle (>95% of those polls found nothing;
    // they consumed a third of the shared EDGAR request budget). Kill switch:
    // false restores the legacy full sweep with no code change.
    public bool UseEventDrivenDiscovery { get; set; } = true;

    // Minimum seconds between "Latest Filings" ATOM feed polls. The feed holds
    // ~100 entries per page and peak dissemination bursts run tens of filings a
    // minute, so the poll interval bounds the realtime layer's blind window.
    public int RecentFeedPollSeconds { get; set; } = 10;

    // Max ATOM pages (100 entries each) walked per poll when every entry is
    // still unseen (first poll after a boot, or a heavy burst).
    public int RecentFeedMaxPages { get; set; } = 5;

    // A feed-flagged filing can be invisible to the company's submissions JSON
    // for minutes — the JSON is served through a CDN that lags acceptance, so a
    // company enumerated seconds after its feed flag legitimately finds nothing
    // and would otherwise drop the filing until the daily-index backstop next
    // morning. Such accessions stay pending and re-dirty their company until
    // the enumeration sees them: at most one retry per this many seconds …
    public int FeedPendingRetrySeconds { get; set; } = 120;

    // … at most this many retries per filing (past a handful the JSON is not
    // merely lagging — abandon with a warning; the daily index owns recovery) …
    public int FeedPendingMaxRetries { get; set; } = 10;

    // … abandoned regardless after this many minutes of wall clock (covers
    // entries that never got an enumeration attempt at all) …
    public int FeedPendingExpiryMinutes { get; set; } = 360;

    // … and at most this many pending re-flags admitted per cycle (oldest
    // first), so a submissions-JSON stall cannot turn every recently flagged
    // filer into a simultaneous re-enumeration storm — the same bounding idea
    // as MaxReconciliationsPerCycle.
    public int MaxPendingReflagsPerCycle { get; set; } = 50;

    // A company whose last full filing enumeration is older than this gets a
    // reconciliation re-sweep — the correctness backstop that converges on the
    // authoritative submissions JSON no matter what the realtime layers missed.
    public int ReconciliationHours { get; set; } = 24;

    // Cap on reconciliation re-sweeps per cycle so a cold start (no stamps yet)
    // drains as a rolling backfill instead of one monster cycle.
    public int MaxReconciliationsPerCycle { get; set; } = 400;

    // A departed filer (an EDGAR filer whose presentation listing no longer trades) that was
    // never enumerated gets one history pass, so its filing list and readers answer. A pass reads
    // a whole company's history, and every stored filing feeds the chunk and embedding queues,
    // so passes run after the cycle's live work, at most this many per due cycle. Zero, the
    // default, leaves the lane off.
    public int MaxDepartedFilerPassesPerCycle { get; set; }

    // Minimum minutes between cycles that run departed filer passes; cycles otherwise run every
    // few seconds, which would make the cap no pace at all.
    public int DepartedFilerPassIntervalMinutes { get; set; } = 15;

    // A departed filer's filings are read through its delisting date plus this many days, which
    // covers the merger close, the last insider reports and the deregistration notices. A CIK
    // that files later (as a subsidiary co-registrant, over the counter or under a new name) is
    // not stored under the retired listing.
    public int DepartedFilerFilingGraceDays { get; set; } = 90;

    // Max daily-index days processed per cycle when catching up after downtime.
    public int DailyIndexMaxDaysPerCycle { get; set; } = 7;

    // Minimum minutes between SEC company-directory syncs in event-driven mode.
    // The legacy sweep synced once per multi-hour cycle; event-driven cycles run
    // every few seconds, so an unthrottled sync would hammer company_tickers.
    public int CompanySyncIntervalMinutes { get; set; } = 60;
}
