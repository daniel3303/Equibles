namespace Equibles.Integrations.Sec.Contracts;

/// <summary>Lets live work hold back a slice of archive work between its requests and documents.</summary>
public interface ISecArchiveRequestGate
{
    /// <summary>Cancelled when the slice must stop rather than wait for its turn.</summary>
    CancellationToken Ended { get; }

    /// <summary>
    /// Waits while live work is running. Returns a token that is cancelled when live work starts
    /// again, or null when the slice should stop and free what it holds.
    /// </summary>
    Task<CancellationToken?> WaitForTurn(CancellationToken cancellationToken);
}
