namespace Equibles.Sec.Mcp.Contracts;

/// <summary>
/// Optional reader of fund directories outside the US, for <c>SearchFunds</c> and <c>GetFundProfile</c>. Without one, both
/// read the SEC Form NPORT-P directory alone, as before. A deployment that also holds other countries' fund registers
/// registers one source: its matches follow the Form NPORT-P matches in a section of their own naming the regime, never
/// ranked or totalled with them, and <c>GetFundProfile</c> reads a fund the Form NPORT-P directory does not resolve through it.
/// </summary>
public interface IFundDirectorySource
{
    /// <summary>
    /// The funds outside the US matching a query, in Markdown, each regime in its own section naming it, with the id to pass
    /// to <c>GetFundProfile</c>; or <c>null</c> when no fund matches.
    /// </summary>
    Task<string> Search(
        string query,
        int maxResults,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// One fund outside the US and its largest stored holdings, in Markdown, naming its regime; or <c>null</c> when the
    /// identifier names no fund the source holds.
    /// </summary>
    Task<string> Profile(
        string fund,
        int maxResults,
        int offset,
        CancellationToken cancellationToken = default
    );
}
