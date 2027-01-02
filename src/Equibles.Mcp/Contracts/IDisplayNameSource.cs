namespace Equibles.Mcp.Contracts;

/// <summary>
/// Optional source of verified display names. The standalone server registers no source.
/// </summary>
public interface IDisplayNameSource
{
    /// <summary>
    /// Return a name against the exact request it was verified for, including its filed spelling.
    /// Omit stale, unknown or ambiguous matches. For a notice, verify the seller label itself before
    /// returning a name, since a notice can name a different seller from the filer.
    /// </summary>
    Task<IReadOnlyDictionary<DisplayNameRequest, string>> Resolve(
        IReadOnlyCollection<DisplayNameRequest> requests,
        CancellationToken cancellationToken = default
    );
}
