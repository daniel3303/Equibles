namespace Equibles.Holdings.Data.Models;

/// <summary>
/// The <see cref="HolderListChange"/> keys and the tables whose triggers bump them; the migration
/// that installs the triggers spells the same names.
/// </summary>
public static class HolderListChangeKeys
{
    /// <summary>HolderRollup and FundSeriesHolderLink, replaced together by the links refresh.</summary>
    public const string Links = "holder_links";

    /// <summary>InstitutionalHolderProfile.</summary>
    public const string Profiles = "holder_profiles";

    /// <summary>HolderSuccession.</summary>
    public const string Successions = "holder_successions";

    /// <summary>HolderQuarterlyMetrics: books, style bands and the newest measured quarter.</summary>
    public const string Metrics = "holder_metrics";

    /// <summary>NportFiling, NportHolding and FundSeries.</summary>
    public const string Nport = "nport";

    /// <summary>
    /// InstitutionalFiling. Every 13F flush rewrites its filings' rollups, mostly unchanged, so
    /// this key only says when a content hash of the table must be read again.
    /// </summary>
    public const string Filings = "institutional_filings";

    /// <summary>InstitutionalHolder, gating its content hash like <see cref="Filings"/>.</summary>
    public const string Holders = "institutional_holders";

    /// <summary>
    /// Not a trigger key: the holdings worker's heartbeat, whose weight is the database's epoch
    /// second when it last beat. Only a writer that commits each 13F rollup with its positions
    /// beats, so a fleet running an older writer (a deferred roll or a rollback) caches nothing.
    /// </summary>
    public const string Writer = "writer";

    /// <summary>How old the newest heartbeat may be before readers stop trusting the digests.</summary>
    public const int WriterLeaseSeconds = 120;

    /// <summary>Every installed trigger's name starts with this.</summary>
    public const string TriggerPrefix = "HolderListChange_";

    /// <summary>How many triggers the migration installs.</summary>
    public const int TriggerCount = 10;
}
