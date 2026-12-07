namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// The registrants a cover page names, as every copy of a combined filing reads them alike: the
/// CIKs it states and whether it names a co-registrant it states no CIK for.
/// </summary>
public class CoverRegistrantSet
{
    /// <summary>Every registrant CIK the cover states, canonical: the filer's and each co-registrant's.</summary>
    public List<string> Ciks { get; set; } = [];

    /// <summary>
    /// True when the cover names a co-registrant only by its file number, so a CIK outside
    /// <see cref="Ciks"/> may still be one of its registrants.
    /// </summary>
    public bool NamesRegistrantWithoutCik { get; set; }
}
