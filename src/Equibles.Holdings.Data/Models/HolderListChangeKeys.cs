using System.Globalization;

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

    /// <summary>
    /// InstitutionalFiling emptied by TRUNCATE, which names no rows; every other write to it moves
    /// the <see cref="QuarterFilings"/> keys of the report dates it touched alongside
    /// <see cref="Filings"/>.
    /// </summary>
    public const string FilingsTruncated = "institutional_filings:truncated";

    /// <summary>
    /// Prefix of the catalog revision emitted by the digest read for the per-quarter filing
    /// triggers.
    /// </summary>
    public const string QuarterFilersTriggerGeneration =
        "institutional_filings:trigger-generation:";

    /// <summary>
    /// Distinct prefix for the per-quarter InstitutionalFiling triggers so legacy binaries checking
    /// <see cref="TriggerPrefix"/> (<see cref="TriggerCount"/>) keep their exact trigger count.
    /// </summary>
    public const string QuarterFilersTriggerPrefix = "QuarterFilersChange_";

    /// <summary>
    /// One quarter's InstitutionalFiling rows: a statement on InstitutionalFiling moves the key of
    /// every report date whose rows it inserted, deleted or changed. The trigger uses the same date
    /// format and maps PostgreSQL infinities back to the corresponding <see cref="DateOnly"/>
    /// bounds.
    /// </summary>
    public static string QuarterFilings(DateOnly reportDate) =>
        "institutional_filings:" + reportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>InstitutionalHolder, gating its content hash like <see cref="Filings"/>.</summary>
    public const string Holders = "institutional_holders";

    /// <summary>
    /// InsiderTransaction and InsiderOwner emptied by TRUNCATE, which names no rows; every other
    /// write to them moves only the <see cref="InsiderIssuer"/> keys of the issuers it touched.
    /// </summary>
    public const string Insider = "insider";

    /// <summary>InsiderOwner updates, including owners whose first filing commits concurrently.</summary>
    public const string InsiderOwners = "insider:owners";

    /// <summary>
    /// One issuer's Forms 3, 4 and 5: a statement on InsiderTransaction moves the key of every
    /// issuer whose rows it inserted, deleted or changed, and a changed InsiderOwner moves the key
    /// of every issuer the owner reported at. The trigger spells it as
    /// <c>'insider:' || "EquityIssuerId"</c>, the uuid's lowercase text with dashes.
    /// </summary>
    public static string InsiderIssuer(Guid issuerId) => "insider:" + issuerId.ToString("D");

    /// <summary>
    /// InstitutionalHolding emptied by TRUNCATE, which names no rows; every other write to it moves
    /// only the <see cref="PositionsAt"/> and <see cref="ListingPositionsAt"/> keys it touched.
    /// </summary>
    public const string Positions = "holdings";

    /// <summary>Prefix of the catalog revision emitted by the digest read for the position triggers.</summary>
    public const string PositionTriggerGeneration = "holdings:trigger-generation:";

    /// <summary>
    /// One issuer's 13F common-share rows at one report date: a statement on InstitutionalHolding
    /// moves the key of every issuer and date whose such rows it inserted or deleted, or changed in
    /// a column the holder list reads. The trigger uses the same date format and maps PostgreSQL
    /// infinities back to the corresponding <see cref="DateOnly"/> bounds.
    /// </summary>
    public static string PositionsAt(Guid issuerId, DateOnly reportDate) =>
        "holdings:"
        + issuerId.ToString("D")
        + ":"
        + reportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// The same rows under one stored listing label, empty for unlabelled rows, so one series of a
    /// fund trust keeps its key through the other series' writes.
    /// </summary>
    public static string ListingPositionsAt(Guid issuerId, DateOnly reportDate, string label) =>
        PositionsAt(issuerId, reportDate) + ":" + label;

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

    /// <summary>How many triggers the migrations install.</summary>
    public const int TriggerCount = 20;
}
