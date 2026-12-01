namespace Equibles.Core.Contracts;

/// <summary>
/// Whether an issuer's own recent filings report dividends on the common shares a listing trades,
/// so an answer that found no stored dividend can tell a gap in our data from a company that pays
/// none.
/// </summary>
public interface IFiledDividendEvidence
{
    /// <summary>Reads the issuer's operating reports of the last two years for a common dividend.</summary>
    /// <param name="equityIssuerId">The issuer whose reports are read.</param>
    /// <param name="usSymbol">
    /// A US listing's ticker, which counts only when the issuer's own 12(b) registration names that
    /// symbol as its common shares; null when the caller already knows the line trades them.
    /// </param>
    /// <param name="today">The day the two-year window of reports ends on.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<FiledDividends> Read(
        Guid equityIssuerId,
        string usSymbol,
        DateOnly today,
        CancellationToken cancellationToken = default
    );
}
