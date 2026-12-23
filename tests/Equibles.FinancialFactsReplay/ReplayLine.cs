namespace Equibles.FinancialFactsReplay;

/// <summary>
/// One line of a base replay: the archive entry, how many facts it yielded, and the indexes of
/// the facts the filter refused (or <c>timeout</c> when it did not finish), tab-separated. The head
/// compares by index, so both sides must read the archive into the same facts in the same order.
/// </summary>
public static class ReplayLine
{
    private const string TimedOut = "timeout";

    public static string Format(string entry, int facts, IEnumerable<int> rejected) =>
        $"{entry}\t{facts}\t{(rejected == null ? TimedOut : string.Join(',', rejected))}";

    public static Dictionary<string, (int Facts, IReadOnlySet<int> Rejected)> Load(string path)
    {
        var results = new Dictionary<string, (int, IReadOnlySet<int>)>();
        foreach (var line in File.ReadLines(path))
        {
            var parts = line.Split('\t');
            if (parts.Length != 3)
                throw new InvalidOperationException($"{path}: malformed replay line '{line}'.");
            results[parts[0]] = (
                int.Parse(parts[1]),
                parts[2] == TimedOut ? null
                : parts[2].Length == 0 ? new HashSet<int>()
                : parts[2].Split(',').Select(int.Parse).ToHashSet()
            );
        }
        return results;
    }
}
