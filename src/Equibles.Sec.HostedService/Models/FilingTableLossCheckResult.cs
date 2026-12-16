namespace Equibles.Sec.HostedService.Models;

public class FilingTableLossCheckResult
{
    public int Clean { get; set; }

    public int Damaged { get; set; }

    public int Ambiguous { get; set; }

    public int NotCompared { get; set; }

    public int Checked => Clean + Damaged + Ambiguous + NotCompared;

    /// <summary>The batch stopped early because a newly stored filing waits to be made searchable.</summary>
    public bool Yielded { get; set; }
}
