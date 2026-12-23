namespace Equibles.Sec.HostedService.Configuration;

/// <summary>
/// Controls the pass that replaces the stored text of earnings releases recorded as damaged (see
/// <see cref="FilingTableLossCheckOptions"/>) with text made from the retained as-filed page.
/// </summary>
public class FilingTextReplacementOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// Filings per batch. A replaced filing is out of search until it is chunked again, and the next batch waits for
    /// that, so this bounds how many are missing at once. It does not wait for their embeddings, so
    /// those can queue up over several batches.
    /// </summary>
    public int BatchSize { get; set; } = 5;

    /// <summary>The pause between two batches while filings are still to be replaced.</summary>
    public int DrainIntervalSeconds { get; set; } = 120;
}
