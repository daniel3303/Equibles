using System.Globalization;
using System.Text.Json;

namespace Equibles.Prices.Repositories.Technicals;

// Reads an indicator list such as "rsi, sma(50), macd(12,26,9), bbands(period=20,stdDev=2)": an id or alias,
// optionally followed by parameters in parentheses, positional or named. A comma inside parentheses separates
// parameters, not indicators. Every surface parses with this one grammar.
public static class TechnicalIndicatorParser
{
    public const int MaxIndicators = 10;
    public const int MaxColumns = 16;

    public static (List<TechnicalIndicatorRequest> Requests, string Error) Parse(
        IEnumerable<string> items
    ) => Parse(string.Join(",", (items ?? []).Where(item => !string.IsNullOrWhiteSpace(item))));

    public static (List<TechnicalIndicatorRequest> Requests, string Error) Parse(string text)
    {
        var (items, splitError) = SplitTopLevel(ArrayElements(text));
        if (splitError != null)
            return ([], splitError);
        if (items.Count == 0)
            return (
                [],
                $"No indicators given. Pass ids such as rsi, sma(50) or macd; the valid ids are {TechnicalIndicatorCatalog.Ids}."
            );

        var requests = new List<TechnicalIndicatorRequest>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var (request, error) = ParseOne(item);
            if (error != null)
                return ([], error);
            // The same indicator twice prints one set of columns.
            if (seen.Add(request.Key))
                requests.Add(request);
        }

        if (requests.Count > MaxIndicators)
            return (
                [],
                $"At most {MaxIndicators} indicators fit one call; {requests.Count} were given."
            );
        var columns = requests.Sum(request => request.Definition.Outputs.Count);
        if (columns > MaxColumns)
            return (
                [],
                $"These indicators print {columns} columns; at most {MaxColumns} fit one call. Split them across two calls."
            );
        return (requests, null);
    }

    private static (TechnicalIndicatorRequest Request, string Error) ParseOne(string item)
    {
        var open = item.IndexOf('(');
        var name = (open < 0 ? item : item[..open]).Trim();
        var definition = TechnicalIndicatorCatalog.Find(name);
        if (definition == null)
            return (
                null,
                $"Unknown indicator '{name}'. The valid ids are {TechnicalIndicatorCatalog.Ids}."
            );

        var arguments = definition.Parameters.Select(parameter => (decimal?)null).ToArray();
        if (open >= 0)
        {
            if (!item.TrimEnd().EndsWith(')'))
                return (null, $"'{item.Trim()}' is missing its closing parenthesis.");
            var inner = item[(open + 1)..item.LastIndexOf(')')];
            var parts = inner.Trim().Length == 0 ? [] : inner.Split(',');
            var position = 0;
            foreach (var part in parts.Select(rawPart => rawPart.Trim()))
            {
                var equals = part.IndexOf('=');
                int index;
                string valueText;
                if (equals >= 0)
                {
                    var parameterName = part[..equals].Trim();
                    index = FindParameter(definition, parameterName);
                    if (index < 0)
                        return (null, NoSuchParameter(definition, parameterName));
                    valueText = part[(equals + 1)..].Trim();
                }
                else
                {
                    index = position++;
                    if (index >= definition.Parameters.Count)
                        return (null, TooManyParameters(definition));
                    valueText = part;
                }

                var parameter = definition.Parameters[index];
                if (
                    !decimal.TryParse(
                        valueText,
                        NumberStyles.Number,
                        CultureInfo.InvariantCulture,
                        out var value
                    )
                )
                    return (
                        null,
                        $"{definition.Id} {parameter.Name} must be a number; '{valueText}' is not."
                    );
                if (parameter.WholeNumber && value != Math.Truncate(value))
                    return (null, $"{definition.Id} {parameter.Name} must be a whole number.");
                if (value < parameter.Min || value > parameter.Max)
                    return (
                        null,
                        $"{definition.Id} {parameter.Name} must be between {TechnicalIndicatorRequest.Format(parameter.Min)} and {TechnicalIndicatorRequest.Format(parameter.Max)}."
                    );
                arguments[index] = value;
            }
        }

        var resolved = arguments
            .Select((value, index) => value ?? definition.Parameters[index].Default)
            .ToList();
        var invalid = definition.Validate?.Invoke(resolved);
        return invalid != null
            ? (null, invalid)
            : (new TechnicalIndicatorRequest(definition, resolved), null);
    }

    // A parameter by its name, or by the name without its Period suffix (fast for fastPeriod, k for kPeriod).
    private static int FindParameter(TechnicalIndicatorDefinition definition, string name)
    {
        var wanted = TechnicalIndicatorCatalog.Normalize(name);
        for (var i = 0; i < definition.Parameters.Count; i++)
        {
            var full = TechnicalIndicatorCatalog.Normalize(definition.Parameters[i].Name);
            var stem =
                full.EndsWith("period") && full.Length > "period".Length
                    ? full[..^"period".Length]
                    : full;
            if (wanted == full || wanted == stem)
                return i;
        }
        return -1;
    }

    private static string NoSuchParameter(TechnicalIndicatorDefinition definition, string name) =>
        definition.Parameters.Count == 0
            ? $"{definition.Id} takes no parameters."
            : $"{definition.Id} has no parameter '{name}'; its parameters are {Describe(definition)}.";

    private static string TooManyParameters(TechnicalIndicatorDefinition definition) =>
        definition.Parameters.Count == 0
            ? $"{definition.Id} takes no parameters."
            : $"{definition.Id} takes {definition.Parameters.Count} parameter{(definition.Parameters.Count == 1 ? "" : "s")}: {Describe(definition)}.";

    // Each parameter with its bounds and default, such as "period (2 to 400, default 20)".
    public static string Describe(TechnicalIndicatorDefinition definition) =>
        string.Join(
            ", ",
            definition.Parameters.Select(parameter =>
                $"{parameter.Name} ({TechnicalIndicatorRequest.Format(parameter.Min)} to {TechnicalIndicatorRequest.Format(parameter.Max)}, default {TechnicalIndicatorRequest.Format(parameter.Default)})"
            )
        );

    // Splits on commas outside parentheses; empty items (a trailing comma) drop out.
    // Models sometimes send the list as a JSON array inside one string ("[\"rsi\", \"sma(50)\"]"); brackets and quotes
    // are never part of the grammar, so such a string reads as its elements instead of an unknown id '["rsi'.
    private static string ArrayElements(string text)
    {
        var trimmed = text?.Trim();
        if (trimmed == null || trimmed.Length < 2 || trimmed[0] != '[' || trimmed[^1] != ']')
            return text;
        try
        {
            var elements = JsonSerializer.Deserialize<string[]>(trimmed);
            return elements == null
                ? text
                : string.Join(",", elements.Where(element => !string.IsNullOrWhiteSpace(element)));
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private static (List<string> Items, string Error) SplitTopLevel(string text)
    {
        var items = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return (items, null);

        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(':
                    if (++depth > 1)
                        return ([], "Parentheses cannot nest in an indicator list.");
                    break;
                case ')':
                    if (--depth < 0)
                        return ([], "An indicator list has a ')' with no '(' before it.");
                    break;
                case ',' when depth == 0:
                    items.Add(text[start..i]);
                    start = i + 1;
                    break;
            }
        }
        if (depth != 0)
            return ([], "An indicator list is missing a closing parenthesis.");
        items.Add(text[start..]);
        return (items.Where(item => !string.IsNullOrWhiteSpace(item)).ToList(), null);
    }
}
