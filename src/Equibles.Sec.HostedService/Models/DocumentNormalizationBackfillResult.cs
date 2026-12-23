namespace Equibles.Sec.HostedService.Models;

public class DocumentNormalizationBackfillResult
{
    public int Processed { get; set; }

    public int Replaced { get; set; }

    public int Unchanged { get; set; }

    public int Failed { get; set; }

    /// <summary>
    /// Priority filings this call found pending and took ahead of the staged queue, whatever became of each.
    /// </summary>
    public int PrioritiesSelected { get; set; }
}
