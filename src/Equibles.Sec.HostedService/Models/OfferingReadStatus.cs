namespace Equibles.Sec.HostedService.Models;

/// <summary>What reading one exempt-offering notice from EDGAR came to.</summary>
public enum OfferingReadStatus
{
    /// <summary>The notice was parsed and stored (or completed in place).</summary>
    Stored,

    /// <summary>Another path stored the same accession first.</summary>
    AlreadyStored,

    /// <summary>EDGAR does not serve the notice, or it never parses; reading it again changes nothing.</summary>
    Unreadable,

    /// <summary>EDGAR was unavailable or throttling; the day must be read again.</summary>
    Outage,
}
