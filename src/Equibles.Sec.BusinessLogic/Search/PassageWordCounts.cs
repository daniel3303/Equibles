using System.Globalization;
using System.Reflection;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// In how many of a large random sample of stored passages each word stands, so a search inside one
/// document weighs its words as the whole index would, without asking it. A host turns that search on
/// by registering the list for the kinds of documents it stores, as a <see cref="Lazy{T}"/>: a list
/// that cannot be read then leaves searches to the index instead of stopping them all.
/// </summary>
public sealed class PassageWordCounts
{
    private readonly Dictionary<string, int> _passagesWith = new(StringComparer.Ordinal);
    private readonly double _unlistedWeight;

    private PassageWordCounts(int passages, double averageWords, double unlistedWeight)
    {
        Passages = passages;
        AverageWords = averageWords;
        _unlistedWeight = unlistedWeight;
    }

    /// <summary>The list for the kinds of documents this library collects itself.</summary>
    public static Lazy<PassageWordCounts> Shipped { get; } =
        Embedded(
            typeof(PassageWordCounts).Assembly,
            "Equibles.Sec.BusinessLogic.Search.passage_word_counts.dat"
        );

    /// <summary>The number of passages in the sample.</summary>
    public int Passages { get; }

    /// <summary>The number of words in an average passage.</summary>
    public double AverageWords { get; }

    /// <summary>A list counted by scripts/update-passage-word-counts.sh and embedded in an assembly.</summary>
    public static Lazy<PassageWordCounts> Embedded(Assembly assembly, string resource) =>
        new(() =>
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource));
            return Read(reader);
        });

    public static PassageWordCounts Read(TextReader reader)
    {
        reader.ReadLine();
        var counts = new PassageWordCounts(
            (int)Figure(reader, "passages"),
            Figure(reader, "words"),
            Figure(reader, "unlisted")
        );
        while (reader.ReadLine() is { } line)
        {
            var words = line.Split(' ');
            var with = int.Parse(words[0], CultureInfo.InvariantCulture);
            foreach (var word in words.Skip(1))
                if (word.Length == 0 || !counts._passagesWith.TryAdd(word, with))
                    throw new InvalidDataException(
                        $"The passage word counts hold an empty or repeated word: \"{word}\"."
                    );
        }
        return counts;
    }

    public bool Lists(string word) => _passagesWith.ContainsKey(word);

    /// <summary>What a passage gains by holding the word (BM25's inverse document frequency).</summary>
    public double WeightOf(string word) =>
        _passagesWith.TryGetValue(word, out var with)
            ? Math.Log(1 + (Passages - with + 0.5) / (with + 0.5))
            : _unlistedWeight;

    private static double Figure(TextReader reader, string name) =>
        reader.ReadLine()?.Split(' ') is [var stated, var figure] && stated == name
            ? double.Parse(figure, CultureInfo.InvariantCulture)
            : throw new InvalidDataException($"The passage word counts lack the line \"{name}\".");
}
