namespace Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;

/// <summary>
/// How a host calculated one figure that no filing states as such, though a filing can stand behind it: the tools
/// show the figure as calculated instead of reported and keep its filing. It says nothing about a period worked out
/// from longer ones (<see cref="Data.Models.FinancialFact.WorkedOutFrom"/>), and no reader selects by it.
/// </summary>
public sealed record FactCalculation
{
    public const string DefaultBasis = "Calculated";
    public const string DefaultMarker = "(calculated)";

    /// <summary>What a statement's Basis column reads.</summary>
    public string Basis
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? DefaultBasis : value;
    } = DefaultBasis;

    /// <summary>How the figure was calculated, one sentence for the answer.</summary>
    public required string Note { get; init; }

    /// <summary>A shorter note for the answer's card; null shows <see cref="Note"/>.</summary>
    public string CardNote { get; init; }

    /// <summary>The mark beside the value in a history or a comparison.</summary>
    public string Marker
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? DefaultMarker : value;
    } = DefaultMarker;
}
