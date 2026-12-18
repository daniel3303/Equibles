namespace Equibles.Sec.HostedService.Models;

public class XbrlDocumentSetRecaptureResult
{
    public int Processed { get; set; }
    public int Grown { get; set; }
    public int Unchanged { get; set; }

    /// <summary>Filings found to carry no XBRL, their misread capture removed.</summary>
    public int Absent { get; set; }
    public int Failed { get; set; }
}
