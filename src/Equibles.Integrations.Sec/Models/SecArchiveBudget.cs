namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// A run budget. Starting a document reserves one slot, including failures. Decoded
/// bytes are charged as reads finish, including probes and partial bodies. A failed
/// decoder can also consume the reserved capacity for a read whose output count is unknown.
/// </summary>
public sealed class SecArchiveBudget
{
    private int _inUse;
    private int _remainingDocuments;
    private long _remainingBytes;

    public SecArchiveBudget(int remainingDocuments, long remainingBytes, int maxDocumentBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(remainingDocuments);
        ArgumentOutOfRangeException.ThrowIfNegative(remainingBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDocumentBytes);
        _remainingDocuments = remainingDocuments;
        _remainingBytes = remainingBytes;
        MaxDocumentBytes = maxDocumentBytes;
    }

    public int RemainingDocuments => Volatile.Read(ref _remainingDocuments);
    public long RemainingBytes => Interlocked.Read(ref _remainingBytes);
    public int MaxDocumentBytes { get; }

    internal bool IsExhausted => RemainingDocuments == 0 || RemainingBytes == 0;

    internal void Begin()
    {
        if (Interlocked.Exchange(ref _inUse, 1) != 0)
            throw new InvalidOperationException("The SEC archive budget is already in use");
    }

    internal void End() => Volatile.Write(ref _inUse, 0);

    internal void ReserveDocument() => Interlocked.Decrement(ref _remainingDocuments);

    internal void Charge(int decodedBytes) => Interlocked.Add(ref _remainingBytes, -decodedBytes);

    internal void Withhold(int readCapacity) => Interlocked.Add(ref _remainingBytes, -readCapacity);
}
