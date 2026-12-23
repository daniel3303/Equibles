using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// The part of a passage a length-limited excerpt shows: the stretch holding the most of the
/// query's words, or the passage's head when the head already holds as many.
/// </summary>
internal readonly record struct ExcerptWindow(int Start, int End)
{
    // The matched words may span this share of the budget; the rest is what lets the window
    // move to a sentence or line start without losing one of them.
    private const double MatchShare = 0.8;

    // An end boundary further back than this share of the budget costs more text than it tidies.
    private const double EndSnapShare = 0.15;

    // A line start, or the capital, quote or bracket after a full stop. "U.S. Treasury" stays
    // whole: a full stop after a lone capital ends an abbreviation more often than a sentence.
    private static readonly Regex Boundary = new(
        @"\n\s*(?=\S)|(?<!\b\p{Lu})[.!?][""”’)]*\s+(?=[\p{Lu}(""“])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    public static ExcerptWindow Find(string passage, string query, int maxChars)
    {
        var head = new ExcerptWindow(0, LastSpace(passage, 0, maxChars));
        var queryWords = SearchWords.In(query);
        if (queryWords.Count == 0)
            return head;

        var matches = Matches(passage, queryWords);
        if (matches.Count == 0)
            return head;

        // More distinct words win; between equals, words the passage uses less often do, since they
        // say more about where the answer is.
        var weights = matches
            .GroupBy(match => match.Text)
            .ToDictionary(group => group.Key, group => 1 + 0.1 / group.Count());
        double Weigh(IEnumerable<SearchWord> words) =>
            words.Select(word => word.Text).Distinct().Sum(word => weights[word]);

        var span = (int)(maxChars * MatchShare);
        List<SearchWord> densest = [];
        var densestWeight = 0.0;
        for (var first = 0; first < matches.Count; first++)
        {
            var limit = matches[first].Start + span;
            var group = matches.Skip(first).TakeWhile(match => match.End <= limit).ToList();
            var weight = Weigh(group);
            if (
                weight > densestWeight + 1e-9
                || (weight > densestWeight - 1e-9 && group.Count > densest.Count)
            )
            {
                densest = group;
                densestWeight = weight;
            }
        }

        if (
            densest.Count == 0
            || Weigh(matches.Where(match => match.End <= head.End)) >= densestWeight - 1e-9
        )
            return head;

        return Around(passage, densest[0].Start, densest.Max(match => match.End), maxChars);
    }

    // Every query word the passage holds, plus the whole query where its words stand together
    // and in order: that is the match a reader looks for, whatever else is near.
    private static List<SearchWord> Matches(string passage, List<SearchWord> queryWords)
    {
        var words = SearchWords.In(passage);
        var telling = SearchWords.Telling(queryWords);
        var matches = words.Where(word => telling.Contains(word.Text)).ToList();
        if (queryWords.Count < 2)
            return matches;

        var wholeQuery = string.Join(' ', queryWords.Select(word => word.Text));
        for (var i = 0; i + queryWords.Count <= words.Count; i++)
        {
            if (queryWords.Where((word, offset) => words[i + offset].Text != word.Text).Any())
                continue;
            matches.Add(
                new SearchWord(wholeQuery, words[i].Start, words[i + queryWords.Count - 1].End)
            );
        }
        return matches.OrderBy(match => match.Start).ToList();
    }

    private static ExcerptWindow Around(string passage, int matchStart, int matchEnd, int maxChars)
    {
        // Centred, but never past the point where the window would run off the passage's end.
        var centred = matchStart - (maxChars - (matchEnd - matchStart)) / 2;
        centred = Math.Clamp(centred, 0, passage.Length - maxChars);

        var earliest = Math.Max(0, matchEnd - maxChars);
        var starts = Boundary
            .Matches(passage)
            .Select(match => match.Index + match.Length)
            .Prepend(0)
            .Where(start => start >= earliest && start <= matchStart)
            .ToList();
        // A row cut from its table's header says less than one under it.
        var start =
            starts.Count > 0
                ? starts
                    .OrderBy(candidate => IsTableBody(passage, candidate))
                    .ThenBy(candidate => Math.Abs(candidate - centred))
                    .First()
                : WordStart(passage, centred, matchStart);

        if (passage.Length - start <= maxChars)
            return new ExcerptWindow(start, passage.Length);

        var end = LastSpace(passage, start, maxChars);
        var snapped = Boundary
            .Matches(passage[start..(start + maxChars)])
            .Select(match => start + match.Index + match.Length)
            .LastOrDefault();
        if (snapped >= matchEnd && snapped >= start + maxChars * (1 - EndSnapShare))
            end = snapped;
        return new ExcerptWindow(start, Math.Max(end, matchEnd));
    }

    private static bool IsTableBody(string passage, int start)
    {
        if (start == 0 || passage[start] != '|')
            return false;
        var above = passage[..start].TrimEnd();
        return above[(above.LastIndexOf('\n') + 1)..].TrimStart().StartsWith('|');
    }

    private static int WordStart(string passage, int from, int matchStart)
    {
        if (from == 0)
            return 0;
        var space = passage.IndexOf(' ', from - 1, matchStart - from + 1);
        return space < 0 ? matchStart : space + 1;
    }

    // The last space inside the budget, so an excerpt never ends mid-word.
    private static int LastSpace(string passage, int start, int maxChars)
    {
        var space = passage.LastIndexOf(' ', start + maxChars - 1, maxChars);
        return space <= start ? start + maxChars : space;
    }
}
