namespace Equibles.Sec.HostedService.Models;

/// <summary>What one prospectus data set holds: its fee tables and what was left out of them.</summary>
public class ProspectusDataSetData
{
    /// <summary>Every accession in the archive, proposals included.</summary>
    public List<string> AccessionNumbers { get; set; } = [];
    public List<ProspectusFeeData> Fees { get; set; } = [];

    /// <summary>Filings that only propose a prospectus.</summary>
    public int ProposalCount { get; set; }

    /// <summary>Fee tables whose class and series tags contradict SEC's own record.</summary>
    public int UnattributedCount { get; set; }

    /// <summary>Forms the reader does not know, which it leaves out.</summary>
    public List<string> UnknownForms { get; set; } = [];
}
