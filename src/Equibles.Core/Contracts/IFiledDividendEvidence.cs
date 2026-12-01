namespace Equibles.Core.Contracts;

/// <summary>
/// Whether an issuer's own recent filings report dividends on its common shares, so an answer that
/// found no stored dividend can tell a gap in our data from a company that pays none.
/// </summary>
public interface IFiledDividendEvidence
{
    Task<FiledDividends> Read(
        Guid equityIssuerId,
        DateOnly today,
        CancellationToken cancellationToken = default
    );
}
