namespace Equibles.Sec.Repositories;

/// <summary>Controls the handling of repeated European reports, bound from "RepeatedReports".</summary>
public class RepeatedReportOptions
{
    /// <summary>
    /// Compares stored texts daily and checks all marks. It sends texts of an earlier converter to the
    /// normalization backfill, so that backfill must be able to read every retained original first.
    /// </summary>
    public bool MarkStored { get; set; }

    /// <summary>Lists and searches show each report once. Keeps the daily check of marks on even without text comparisons.</summary>
    public bool ListOnce { get; set; }
}
