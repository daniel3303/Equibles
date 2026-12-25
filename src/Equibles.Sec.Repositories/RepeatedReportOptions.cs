namespace Equibles.Sec.Repositories;

/// <summary>Controls the handling of repeated European reports, bound from "RepeatedReports".</summary>
public class RepeatedReportOptions
{
    /// <summary>
    /// Runs the daily pass over the stored reports. It sends texts of an earlier converter to the
    /// normalization backfill, so that backfill must be able to read every retained original first.
    /// </summary>
    public bool MarkStored { get; set; }

    /// <summary>Lists and searches show each report once. Turn it on after the first pass has finished.</summary>
    public bool ListOnce { get; set; }
}
