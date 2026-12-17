namespace Equibles.Sec.HostedService.Configuration;

/// <summary>
/// Controls the pass that compares stored earnings-release text with the retained as-filed page and records which
/// filings lost table figures or headings. It reads stored files only and changes no text.
/// </summary>
public class FilingTableLossCheckOptions
{
    public bool Enabled { get; set; }

    public int BatchSize { get; set; } = 20;

    /// <summary>The pause between two batches while filings are still to be compared.</summary>
    public int DrainIntervalSeconds { get; set; } = 60;

    /// <summary>The earliest filing date compared.</summary>
    public DateOnly ReportedSince { get; set; } = new(2024, 12, 1);

    /// <summary>
    /// The largest as-filed page read, before compression; its markup tree takes many times its size in memory.
    /// </summary>
    public long MaxOriginalBytes { get; set; } = 16L * 1024 * 1024;
}
