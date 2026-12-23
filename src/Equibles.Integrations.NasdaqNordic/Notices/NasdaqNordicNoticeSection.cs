namespace Equibles.Integrations.NasdaqNordic.Notices;

// The facts a notice gives of one security, each under the label the notice writes. A table can give each share class a
// column of its own, and a notice about a share and its equity rights heads each with its kind.
internal sealed class NasdaqNordicNoticeSection
{
    private const string EquityRights = "Equity Rights";

    private static readonly HashSet<string> Headings = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shares",
        EquityRights,
    };

    private static readonly HashSet<string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        "isin",
        "isin code",
        "isin-code",
        "old isin code",
        "current isin",
        "new isin code",
        "first day of trading with new isin code",
        "short name",
        "trading code",
        "old symbol",
        "new symbol",
        "order book id",
        "orderbook id",
        "mic",
        "mic code",
        "trading currency",
        "segment",
    };

    private readonly Dictionary<string, string> _facts = new(StringComparer.OrdinalIgnoreCase);

    public bool IsShare { get; private init; }

    public string Isin => this["isin"] ?? this["isin code"] ?? this["isin-code"];
    public string Symbol => this["short name"] ?? this["trading code"];
    public string OrderBookId => this["order book id"] ?? this["orderbook id"];
    public string MarketIdentifierCode => this["mic code"] ?? this["mic"];

    public string this[string label] => _facts.GetValueOrDefault(label);

    // "label: value", in one paragraph or in a row's cells. Null when a label states two values of one security, or the rows
    // of a table disagree on how many securities it describes.
    public static List<NasdaqNordicNoticeSection> Read(string text)
    {
        var sections = new List<NasdaqNordicNoticeSection>();
        var table = new List<NasdaqNordicNoticeSection>();
        var ofShares = true;
        foreach (var line in text.Split('\n'))
        {
            if (Headings.Contains(line))
            {
                ofShares = !string.Equals(line, EquityRights, StringComparison.OrdinalIgnoreCase);
                table = [];
                continue;
            }
            var cells = line.Split('\t');
            if (cells.Length == 1)
                cells = line.Split(':', 2);
            var label = cells[0].Trim().TrimEnd(':').TrimEnd();
            var values = cells.Skip(1).Select(value => value.Trim()).ToList();
            if (!Labels.Contains(label) || values.All(value => value.Length == 0))
                continue;
            if (table.Count == 0)
            {
                table =
                [
                    .. values.Select(_ => new NasdaqNordicNoticeSection { IsShare = ofShares }),
                ];
                sections.AddRange(table);
            }
            if (
                values.Count != table.Count
                || table.Zip(values).Any(pair => !pair.First.Add(label, pair.Second))
            )
                return null;
        }
        return sections;
    }

    private bool Add(string label, string value) =>
        value.Length > 0 && (_facts.TryAdd(label, value) || _facts[label] == value);
}
