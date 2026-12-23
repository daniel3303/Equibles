namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>Words and figures with how often each occurs.</summary>
internal sealed class TokenCounts
{
    private readonly Dictionary<string, int> _counts = [];

    public TokenCounts(IEnumerable<string> tokens)
    {
        foreach (var token in tokens)
            _counts[token] = _counts.GetValueOrDefault(token) + 1;
    }

    public TokenCounts(IEnumerable<FilingTextRow> rows)
        : this(rows.SelectMany(TokensOf)) { }

    public bool IsEmpty => _counts.Count == 0;

    public IEnumerable<string> Tokens => _counts.Keys;

    public int Count(string token) => _counts.GetValueOrDefault(token);

    public bool Contains(string token) => _counts.ContainsKey(token);

    public void Subtract(TokenCounts other)
    {
        foreach (var (token, count) in other._counts)
        {
            if (!_counts.TryGetValue(token, out var own))
                continue;
            if (own > count)
                _counts[token] = own - count;
            else
                _counts.Remove(token);
        }
    }

    public TokenCounts Without(TokenCounts other)
    {
        var rest = new TokenCounts(_counts.SelectMany(c => Enumerable.Repeat(c.Key, c.Value)));
        rest.Subtract(other);
        return rest;
    }

    public bool Take(string token)
    {
        if (!_counts.TryGetValue(token, out var count))
            return false;
        if (count > 1)
            _counts[token] = count - 1;
        else
            _counts.Remove(token);
        return true;
    }

    /// <summary>Takes the words and figures of a row, and gives those that were there.</summary>
    public List<string> Take(FilingTextRow row) => TokensOf(row).Where(Take).ToList();

    // Without the sign: a dash in a heading is punctuation.
    private static IEnumerable<string> TokensOf(FilingTextRow row) =>
        row.Words.Concat(row.Figures.Where(f => !f.IsNil).Select(f => f.Digits));
}
