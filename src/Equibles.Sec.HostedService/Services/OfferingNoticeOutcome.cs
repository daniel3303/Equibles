namespace Equibles.Sec.HostedService.Services;

/// <summary>What became of one offering notice a reader tried to ingest.</summary>
public enum OfferingNoticeOutcome
{
    /// <summary>Parsed and staged (or an existing row enriched); saved with the day.</summary>
    Stored,

    /// <summary>Not a usable notice (no XML, malformed, no form data); re-reading cannot change that.</summary>
    Skipped,

    /// <summary>EDGAR did not answer; the notice is read again on the next pass over its day.</summary>
    Transient,

    /// <summary>The cycle's request budget ran out before the notice was read.</summary>
    OutOfBudget,
}
