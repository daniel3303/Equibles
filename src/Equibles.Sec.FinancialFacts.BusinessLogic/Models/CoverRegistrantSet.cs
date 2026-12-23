namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// The registrants a cover page names, as every copy of a combined filing reads them alike: the
/// CIKs it states and the file numbers of co-registrants it states no CIK for.
/// </summary>
public class CoverRegistrantSet
{
    /// <summary>Every registrant CIK the cover states, canonical: the filer's and each co-registrant's.</summary>
    public List<string> Ciks { get; set; } = [];

    /// <summary>
    /// The file numbers of co-registrants the cover names by file number only and whose CIK is not
    /// known, so a CIK outside <see cref="Ciks"/> may still be one of its registrants.
    /// </summary>
    public List<string> FileNumbersWithoutCik { get; set; } = [];

    public bool NamesRegistrantWithoutCik => FileNumbersWithoutCik.Count > 0;
}
