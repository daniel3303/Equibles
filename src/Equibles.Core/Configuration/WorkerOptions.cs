namespace Equibles.Core.Configuration;

public class WorkerOptions
{
    public DateTime? MinSyncDate { get; set; }
    public List<string> TickersToSync { get; set; } = [];

    /// <summary>
    /// Pause after each quarterly 13F bulk-import write batch. The importer releases its database
    /// scope before waiting, giving request traffic a bounded window between sustained replay
    /// transactions. Realtime filing ingestion does not use this pause.
    /// </summary>
    public int HoldingsBulkBatchPauseMilliseconds { get; set; }

    /// <summary>Apply late-number decisions at 13F import and recover changed filings.</summary>
    public bool EnforceLateCusipPositions { get; set; }

    /// <summary>
    /// Readings of share-exchange filings made by a reader older than this count as unread, so their
    /// pairs are asked for again. The rows stay as they are.
    /// </summary>
    public int ReorgExchangeReaderFloor { get; set; }

    /// <summary>
    /// How many 13F quarter books one refresh round rebuilds. Each round checks every book first, so larger rounds
    /// clear a mass change in fewer checks; the default keeps a round of the largest books under two seconds.
    /// </summary>
    public int HoldingsQuarterBooksPerRound { get; set; } = 12;

    /// <summary>
    /// Pause after each batch the insider filing reprocess commits. A parser-version bump re-reads
    /// every stored filing back to back, so the pause leaves the database room for other writers.
    /// </summary>
    public int InsiderReprocessBatchPauseMilliseconds { get; set; }

    /// <summary>
    /// Caps how many listed series the corporate-action adjustment pass re-syncs per cycle, so the
    /// one-time universe backfill throttles against the price feed's shared request limiter instead of
    /// re-pulling every series' full history at once. Series beyond the cap stay pending and are
    /// picked up on later cycles.
    /// </summary>
    public int MaxCorporateActionPriceReconciliationsPerCycle { get; set; } = 50;

    /// <summary>
    /// Whether the rows a fund listing carries from the company that used its ticker before it are moved
    /// to that company's listing or withdrawn, and the FINRA and fails-to-deliver imports stop filing
    /// them. Off, the fund starts are still recorded and the pass logs what it would do, but no row, import
    /// or other start changes.
    /// </summary>
    public bool ReconcileReusedFundSymbols { get; set; }

    /// <summary>
    /// The same for a company, not a fund, that took the ticker of a closed one: whether the rows proven to
    /// be the closed company's are moved to its listing, the fails archive is read again by each row's own
    /// number, and the imports stop filing them. Off, a daily check stores what it would do and changes
    /// nothing else. Rows it cannot prove stay where they are either way.
    /// </summary>
    public bool ReconcileReusedCompanySymbols { get; set; }
}
