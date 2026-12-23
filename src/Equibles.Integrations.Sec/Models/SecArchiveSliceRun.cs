namespace Equibles.Integrations.Sec.Models;

/// <summary>How a slice ended and what it spent.</summary>
public sealed record SecArchiveSliceRun(
    SecArchiveRunResult Result,
    int DocumentAttempts,
    long DecodedBytes,
    int ListingRequests
);
