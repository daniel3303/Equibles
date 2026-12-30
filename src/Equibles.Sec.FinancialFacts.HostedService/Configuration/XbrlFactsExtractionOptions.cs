using Equibles.Worker;

namespace Equibles.Sec.FinancialFacts.HostedService.Configuration;

/// <summary>
/// Options for the dimensional-fact extraction sweep. The sweep is local
/// (database + CPU only — it reads already-captured envelopes, never EDGAR),
/// so the batch size bounds per-cycle memory, not a request budget.
/// </summary>
public class XbrlFactsExtractionOptions : ScraperOptions
{
    /// <summary>Documents processed per drain iteration.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// Stored reports whose cover is read again each cycle for its share-class evidence
    /// (<c>CoverEvidenceReplay</c>); 0 reads none. Each one is a whole envelope parsed again,
    /// so the value bounds the work a cycle adds after the sweep.
    /// </summary>
    public int CoverEvidenceReplayPerCycle { get; set; }

    /// <summary>
    /// Archived annual and quarterly reports of departed SEC filers whose facts are read each cycle
    /// (<c>ArchivedReportExtraction</c>); 0 reads none. They are opened after the live sweep and never join its queue.
    /// </summary>
    public int ArchivedReportsPerCycle { get; set; }
}
