namespace Equibles.Holdings.BusinessLogic.Contracts;

/// <summary>
/// Optional deployment seam: builds the public page URL or site-relative path for an
/// institutional holder so holdings and institution tools can print the direct canonical address
/// instead of leaving callers to assemble one from a bare CIK. The framework registers no
/// implementation — a deployment with public institution pages registers its own, and renderers
/// omit institution links when none is registered.
/// </summary>
public interface IInstitutionLinkBuilder
{
    /// <summary>
    /// Canonical page URL or site-relative path for the stored holder (<paramref name="cik"/>
    /// and <paramref name="name"/> must be the stored holder's own spelling, never a curated,
    /// annotated, or alternate name), or null when no page link applies.
    /// </summary>
    string BuildInstitutionUrl(string cik, string name);
}
