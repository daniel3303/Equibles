namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// One ESMA wider-narrower anchor between a filer concept and an IFRS concept. With
/// <see cref="IfrsIsWider"/> the filer concept is a part of the IFRS one; without it the IFRS concept is a part
/// of the filer's.
/// </summary>
public class EsefConceptAnchor
{
    public string Namespace { get; init; }

    public string Name { get; init; }

    /// <summary>Local name of the IFRS concept (<c>ifrs-full</c>).</summary>
    public string IfrsName { get; init; }

    public bool IfrsIsWider { get; init; }
}
