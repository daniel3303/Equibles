namespace Equibles.Integrations.Sec;

/// <summary>A search answer that is partial, answers another query, or cannot be read.</summary>
public sealed class SecSearchIncompleteException(
    string reason,
    int? statedTotal = null,
    Exception innerException = null
) : Exception($"SEC's search answer is incomplete: {reason}.", innerException)
{
    public int? StatedTotal { get; } = statedTotal;
}
