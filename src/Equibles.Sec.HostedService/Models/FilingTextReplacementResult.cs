using Equibles.Sec.Data.Models;

namespace Equibles.Sec.HostedService.Models;

public class FilingTextReplacementResult
{
    public int Replaced { get; set; }

    /// <summary>Filings left as they were, by reason.</summary>
    public Dictionary<FilingTextDeferral, int> Deferred { get; } = [];

    /// <summary>Filings whose text or page changed between the read of the batch and their turn.</summary>
    public int Skipped { get; set; }

    public int Processed => Replaced + Skipped + Deferred.Values.Sum();

    /// <summary>The batch stopped early because other text waits to be made searchable.</summary>
    public bool Yielded { get; set; }
}
