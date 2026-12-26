using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// How each passage entered one ranking, before fusion discards that distinction. Only the corpus
/// vector search can find a passage independently of the words that put it in the keyword pool.
/// </summary>
internal sealed class FundSearchEvidence(
    string query,
    SearchMatch match,
    HashSet<Guid> anyOnly = null
)
{
    private readonly Dictionary<Guid, (List<TypedWord> Terms, bool All)> _keywords = [];
    private readonly List<TypedWord> _original = PlainQuery.Read(
        ChunkRepository.BoundSearchText(query)
    );
    private bool _triedAny;
    public HashSet<Guid> Corpus { get; } = [];
    public bool FullText { get; set; }
    public HashSet<Guid> RetryAsAny { get; } = [];

    public FundPassageScope ConjunctionScope(FundPassageScope fund) =>
        anyOnly is { Count: > 0 } ? fund.Except(anyOnly) : fund;

    public void Found(IEnumerable<Chunk> hits, string text, bool all)
    {
        _triedAny |= !all;
        var terms =
            text == query ? _original : PlainQuery.Read(ChunkRepository.BoundSearchText(text));
        // An actual second hit can prove a weaker match on the cut, even for an id already ranked.
        foreach (var hit in hits)
            _keywords[hit.Id] = (terms, all);
    }

    public Chunk BestPart(Chunk chunk, List<Chunk> parts, out bool unverified)
    {
        unverified = false;
        if (match == SearchMatch.Phrase)
        {
            var phrase = IndexWords.Of(query).ToList();
            return parts
                .Where(part => Holds(IndexWords.Of(part.Content).ToList(), phrase))
                .MaxBy(part => part.Content.Length);
        }

        var keyword = _keywords.TryGetValue(chunk.Id, out var pass);
        if (!keyword && anyOnly?.Contains(chunk.Id) == true)
            return null;
        var terms = keyword ? pass.Terms : _original;
        if (terms == null || (!keyword && !Corpus.Contains(chunk.Id)))
        {
            unverified = true;
            return null;
        }

        // A form or ticker is indexed beside every passage. It can satisfy a required term
        // without saying anything about which fund the passage discusses.
        var content = terms.Where(term => !PassageRanking.NamesDocument(term, chunk)).ToList();
        var telling = content
            .Where(term => term.Words.Any(word => !Bm25QueryReducer.IsStopWord(word)))
            .ToList();
        if (telling.Count == 0)
            telling = content;
        var best = (Part: (Chunk)null, Score: 0);
        foreach (var part in parts)
        {
            var words = IndexWords.Of(part.Content).ToList();
            var score = telling.Count(term => Holds(words, term.Words));
            if (score == 0)
                continue;
            if (keyword && pass.All && !content.TrueForAll(term => Holds(words, term.Words)))
            {
                if (!_triedAny)
                    RetryAsAny.Add(chunk.Id);
                continue;
            }
            if (
                score > best.Score
                || score == best.Score && part.Content.Length > best.Part.Content.Length
            )
                best = (part, score);
        }
        if (best.Part != null)
            return best.Part;

        // A stop word alone can put a semantic result in the OR pool. Only telling words in the
        // other fund veto a genuinely independent match with no lexical evidence of its own.
        if (!Corpus.Contains(chunk.Id) || (keyword && pass.All))
            return null;
        var whole = IndexWords.Of(chunk.Content).ToList();
        return telling.Exists(term => Holds(whole, term.Words))
            ? null
            : parts.MaxBy(part => part.Content.Length);
    }

    private static bool Holds(List<string> words, IReadOnlyList<string> term)
    {
        if (term.Count == 0)
            return false;
        for (var start = 0; start + term.Count <= words.Count; start++)
        {
            var offset = 0;
            while (offset < term.Count && words[start + offset] == term[offset])
                offset++;
            if (offset == term.Count)
                return true;
        }
        return false;
    }
}
