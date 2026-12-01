using System.Globalization;

namespace Equibles.Prices.Repositories.Technicals;

// One indicator asked for, with every parameter resolved (defaults filled in).
public sealed class TechnicalIndicatorRequest
{
    public TechnicalIndicatorRequest(
        TechnicalIndicatorDefinition definition,
        IReadOnlyList<decimal> arguments
    )
    {
        Definition = definition;
        Arguments = arguments;
    }

    public TechnicalIndicatorDefinition Definition { get; }

    public IReadOnlyList<decimal> Arguments { get; }

    // The canonical spelling, such as sma(50); also the REST column key.
    public string Key => Arguments.Count == 0 ? Definition.Id : $"{Definition.Id}({ArgumentList})";

    // The heading spelling, such as SMA(50).
    public string Label =>
        Arguments.Count == 0 ? Definition.ShortName : $"{Definition.ShortName}({ArgumentList})";

    // Parameter names with their values, such as period=50.
    public string ParameterText =>
        string.Join(
            ", ",
            Definition.Parameters.Select(
                (parameter, index) => $"{parameter.Name}={Format(Arguments[index])}"
            )
        );

    public int WarmupBars => Definition.Anchored ? 0 : Definition.WarmupBars(Arguments);

    public int? ReadsBack => Definition.ReadsBack(Arguments);

    public string ColumnLabel(TechnicalIndicatorOutput output) =>
        Definition.Outputs.Count == 1 ? Label : $"{Label} {output.Label}";

    public string ColumnKey(TechnicalIndicatorOutput output) =>
        Definition.Outputs.Count == 1 ? Key : $"{Key}.{output.Key}";

    private string ArgumentList => string.Join(",", Arguments.Select(Format));

    internal static string Format(decimal value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);
}
