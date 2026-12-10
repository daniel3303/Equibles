namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// One summation-item arc of an ESEF report's calculation linkbase: within <see cref="Role"/>, the child concept
/// adds <see cref="Weight"/> times its value to the parent's total. An IFRS end has no namespace.
/// </summary>
public class EsefCalculationArc
{
    /// <summary>The <c>xlink:role</c> of the calculation link, which scopes the arc to one statement or note.</summary>
    public string Role { get; init; }

    public string ParentNamespace { get; init; }

    public string ParentName { get; init; }

    public bool ParentIsIfrs { get; init; }

    public string ChildNamespace { get; init; }

    public string ChildName { get; init; }

    public bool ChildIsIfrs { get; init; }

    public decimal Weight { get; init; }
}
