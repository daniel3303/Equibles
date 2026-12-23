namespace Equibles.FinancialFactsReplay;

/// <summary>The tool's <c>--name value</c> options.</summary>
public sealed class ReplayOptions
{
    private readonly Dictionary<string, string> _values = [];

    public static ReplayOptions Parse(string[] args)
    {
        var options = new ReplayOptions();
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                throw new InvalidOperationException($"Unexpected argument '{args[i]}'.");
            options._values[args[i][2..]] = args[++i];
        }
        return options;
    }

    public string Get(string name) => _values.GetValueOrDefault(name);

    public string Required(string name) =>
        Get(name) ?? throw new InvalidOperationException($"--{name} is required.");
}
