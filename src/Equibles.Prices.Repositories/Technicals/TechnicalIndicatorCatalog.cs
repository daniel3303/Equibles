using Equibles.Prices.Repositories.Technicals.Catalog;

namespace Equibles.Prices.Repositories.Technicals;

// Every indicator the platform serves, by family, in the order catalogue listings show them. An entry says how to
// call its formula (in Formulas/, or TechnicalIndicatorService for the first indicators), how far it reads back and
// what it prints.
public static class TechnicalIndicatorCatalog
{
    // The most bars any entry may read before a range; bounds one request's price read.
    public const int MaxWarmupBars = 2000;

    public static IReadOnlyList<TechnicalIndicatorDefinition> All { get; } =
    [
        .. TrendIndicators.All,
        .. MomentumIndicators.All,
        .. VolatilityIndicators.All,
        .. VolumeIndicators.All,
    ];

    private static readonly Dictionary<string, TechnicalIndicatorDefinition> ByName =
        All.SelectMany(definition =>
                definition
                    .Aliases.Append(definition.Id)
                    .Select(name => (Name: Normalize(name), Definition: definition))
            )
            .ToDictionary(entry => entry.Name, entry => entry.Definition);

    // An id or alias, ignoring case, spaces, dashes and underscores (Bollinger_Bands, bollinger-bands).
    public static TechnicalIndicatorDefinition Find(string name) =>
        name == null ? null : ByName.GetValueOrDefault(Normalize(name));

    public static string Ids => string.Join(", ", All.Select(definition => definition.Id));

    internal static string Normalize(string name) =>
        new string(
            name.Where(character => character is not (' ' or '-' or '_')).ToArray()
        ).ToLowerInvariant();
}
