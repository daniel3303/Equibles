using System.Numerics;
using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// Ranks the passages of one document for a query by the keyword index's own formula (BM25), with
/// the weight of each word taken from <see cref="PassageWordCounts"/> instead of the index.
/// </summary>
internal static class PassageRanking
{
    // The index's two settings of BM25: how soon repeats of a word stop counting, and how much of
    // a passage's length counts against it.
    private const double Saturation = 1.2;
    private const double LengthShare = 0.75;

    /// <summary>The passages that hold a word of the query, best first, ties in reading order.</summary>
    public static List<RankedPassage> Rank(
        IReadOnlyList<Chunk> passages,
        IReadOnlyList<TypedWord> query,
        PassageWordCounts counts
    )
    {
        if (passages.Count == 0)
            return [];

        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var word in query.SelectMany(typed => typed.Words))
            numbers.TryAdd(word, numbers.Count);
        var numberOf = numbers.GetAlternateLookup<ReadOnlySpan<char>>();
        var rows = query
            .Select(typed => typed.Words.Select(word => numbers[word]).ToArray())
            .ToArray();
        var weights = query
            .Select(typed => (Saturation + 1) * typed.Words.Sum(counts.WeightOf))
            .ToArray();
        var everywhere = query.Select(typed => NamesDocument(typed, passages[0])).ToArray();

        var ranked = new List<RankedPassage>();
        var found = new List<(int Word, int Place)>();
        foreach (var passage in passages)
        {
            found.Clear();
            var length = 0;
            foreach (var word in IndexWords.Of(passage.Content))
            {
                if (numberOf.TryGetValue(word, out var number))
                    found.Add((number, length));
                length++;
            }

            var damping =
                Saturation
                * (1 - LengthShare + LengthShare * IndexedLength(length) / counts.AverageWords);
            var score = 0d;
            var held = 0;
            for (var typed = 0; typed < rows.Length; typed++)
            {
                var times = CountRows(found, rows[typed]);
                score += weights[typed] * times / (times + damping);
                if (times > 0 || everywhere[typed])
                    held++;
            }
            if (held > 0)
                ranked.Add(new RankedPassage(passage, score, held == rows.Length));
        }
        return ranked
            .OrderByDescending(passage => passage.Score)
            .ThenBy(passage => passage.Passage.Index)
            .ToList();
    }

    // The index also looks for each typed word in the ticker and the form code stored beside every
    // passage, so a word that names the document itself is found in all of them.
    internal static bool NamesDocument(TypedWord typed, Chunk passage) =>
        string.Equals(typed.Text, passage.Ticker, StringComparison.OrdinalIgnoreCase)
        || typed.Words.SequenceEqual(IndexWords.Of(passage.DocumentType?.Value).ToList());

    // How often the words stand in a row, overlapping rows included.
    private static int CountRows(List<(int Word, int Place)> found, int[] row)
    {
        var times = 0;
        for (var start = 0; start + row.Length <= found.Count; start++)
        {
            var next = 0;
            while (
                next < row.Length && found[start + next] == (row[next], found[start].Place + next)
            )
                next++;
            if (next == row.Length)
                times++;
        }
        return times;
    }

    // The index keeps a passage's length in one byte: exact up to 40 words, then rounded down to
    // one of eight steps per doubling.
    private static int IndexedLength(int words)
    {
        var above = words - 24;
        if (above < 16)
            return words;
        var dropped = BitOperations.Log2((uint)above) - 3;
        return 24 + (above >> dropped << dropped);
    }
}
