using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>
/// Tells which declared funds a line titles. A title is one or more declared names and nothing else but report words
/// and the named fund's own classes and tickers; a sentence that mentions a fund is not one.
/// </summary>
internal sealed class FundTitleReader
{
    public const int MaxTitleKeyLength = 400;

    private static readonly Regex TickerToken = new(
        "[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    // Two series under one name or ticker cannot be told apart by it.
    private readonly (string Key, int Fund)[] _names;
    private readonly Dictionary<string, int> _tickers;
    private readonly SearchValues<string> _anyName;
    private readonly string[][] _ownWords;
    private readonly IReadOnlyList<DeclaredFundSeries> _funds;

    public FundTitleReader(IReadOnlyList<DeclaredFundSeries> funds)
    {
        _funds = funds;
        _ownWords = new string[funds.Count][];
        _names = funds
            .Select((fund, index) => (Key: FundTitleKey.Of(fund.Name), Fund: index))
            .Where(name => name.Key.Length > 0)
            .GroupBy(name => name.Key)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .OrderByDescending(name => name.Key.Length)
            .ToArray();
        _tickers = funds
            .SelectMany(
                (fund, index) =>
                    fund
                        .Classes.Select(declared =>
                            (Key: FundTitleKey.Of(declared.Ticker), Fund: index)
                        )
                        .Where(ticker => ticker.Key.Length > 0)
                        .Distinct()
            )
            .GroupBy(ticker => ticker.Key)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Fund, StringComparer.Ordinal);
        _anyName = SearchValues.Create(
            _names.Select(name => name.Key).ToArray(),
            StringComparison.Ordinal
        );
    }

    /// <summary>The funds the key titles, in order and each once; null when the key is no title.</summary>
    public IReadOnlyList<int> Read(string key)
    {
        if (key.Length is 0 or > MaxTitleKeyLength || Split(key) is not { } parts)
            return null;
        if (parts.Funds.Count == 0)
            return FundReportWords.Only(key) ? [] : null;
        return parts.Between.All(rest => IsTitleWords(rest, parts.Funds)) ? parts.Funds : null;
    }

    /// <summary>As <see cref="Read"/>, for a title that also carries the name of the registrant.</summary>
    public IReadOnlyList<int> ReadUnderFamily(string key)
    {
        if (key.Length is 0 or > MaxTitleKeyLength || Split(key) is not { Funds.Count: > 0 } parts)
            return null;
        return parts.Between.All(rest =>
            IsTitleWords(rest, parts.Funds) || UndeclaredTitle.IsFamily(rest)
        )
            ? parts.Funds
            : null;
    }

    /// <summary>The first fund the key names from this position on, within the reach; or null.</summary>
    public int? FirstNamed(string key, int position, int reach)
    {
        var next = key.AsSpan(position, Math.Min(reach, key.Length - position))
            .IndexOfAny(_anyName);
        return next < 0 ? null : LongestAt(key, position + next).Fund;
    }

    /// <summary>
    /// Whether the key is a piece of the fund's title: part of its name set over two lines, or its ticker and exchange.
    /// </summary>
    public bool IsPieceOf(int fund, string key) =>
        key.Length > 0
        && (
            FundTitleKey.Of(_funds[fund].Name).Contains(key, StringComparison.Ordinal)
            || HasOnlyWordsOf(fund, key)
        );

    /// <summary>
    /// The fund whose uniquely declared ticker this heading states, alone or with neutral report words; or null.
    /// </summary>
    public int? ReadTickerHeading(string line, string key)
    {
        if (
            _tickers.Count == 0
            || key.Length is 0 or > MaxTitleKeyLength
            || !UndeclaredTitle.IsTitleLine(line)
        )
            return null;
        if (_tickers.TryGetValue(key, out var exact))
            return exact;

        int? matched = null;
        var rest = new StringBuilder(key.Length);
        foreach (
            var word in TickerToken
                .Matches(FundTitleKey.WithoutMarkup(line))
                .Select(token => token.Value.ToLowerInvariant())
        )
        {
            if (_tickers.TryGetValue(word, out var fund))
            {
                if (matched is { } other && other != fund)
                    return null;
                matched = fund;
            }
            else
            {
                rest.Append(word);
            }
        }

        var remaining = rest.ToString();
        return
            matched is { } single
            && FundReportWords.Only(remaining)
            && !FundReportWords.OpensPart(remaining)
            ? single
            : null;
    }

    public bool IsName(string key) => _names.Any(name => name.Key == key);

    private bool IsTitleWords(string rest, List<int> funds) =>
        FundReportWords.Only(rest) || funds.Any(fund => HasOnlyWordsOf(fund, rest));

    // The names in the key and what stands between them; null when a name could be one of two.
    private (List<int> Funds, List<string> Between)? Split(string key)
    {
        var funds = new List<int>();
        var rest = new List<string>();
        var position = 0;
        while (position < key.Length)
        {
            var next = key.AsSpan(position).IndexOfAny(_anyName);
            if (next < 0)
                break;
            next += position;
            var name = LongestAt(key, next);
            if (IsAmbiguous(key, next, name.Key))
                return null;
            rest.Add(key[position..next]);
            if (!funds.Contains(name.Fund))
                funds.Add(name.Fund);
            position = next + name.Key.Length;
        }
        rest.Add(key[position..]);
        return (funds, rest);
    }

    private (string Key, int Fund) LongestAt(string key, int position) =>
        _names.FirstOrDefault(name =>
            key.AsSpan(position).StartsWith(name.Key, StringComparison.Ordinal)
        );

    // "Buffer ETF - January" beside its sibling "Buffer ETF", over a page dated January 31: either could be meant.
    private bool IsAmbiguous(string key, int position, string longest)
    {
        var after = position + longest.Length;
        return after < key.Length
            && char.IsAsciiDigit(key[after])
            && _names.Any(shorter =>
                shorter.Key.Length < longest.Length
                && longest.StartsWith(shorter.Key, StringComparison.Ordinal)
                && FundReportWords.Only(longest[shorter.Key.Length..])
            );
    }

    // Report words and the fund's own classes and tickers. The longest goes first, as one class's name can begin another's.
    private bool HasOnlyWordsOf(int fund, string key) =>
        FundReportWords.Only(key)
        || key.Split(OwnWords(fund), StringSplitOptions.RemoveEmptyEntries)
            .All(FundReportWords.Only);

    private string[] OwnWords(int fund) =>
        _ownWords[fund] ??= _funds[fund]
            .Classes.SelectMany(declared => new[] { declared.Name, declared.Ticker })
            .Select(FundTitleKey.Of)
            .Where(word => word.Length > 1)
            .Distinct()
            .OrderByDescending(word => word.Length)
            .ToArray();
}
