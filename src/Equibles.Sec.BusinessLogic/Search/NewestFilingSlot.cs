using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// Relevance ranking ignores dates, so one company's undated search by form is mostly answered
/// from old filings of that form. This gives one result to the newest filing of each asked form
/// when that filing holds a passage matching the query at least as well as the one it replaces.
/// </summary>
internal static class NewestFilingSlot
{
    /// <param name="pool">Every candidate, best first, past the results the caller asked for.</param>
    public static List<Chunk> Fill(
        List<Chunk> pool,
        string query,
        IReadOnlyCollection<DocumentType> documentTypes,
        int maxResults
    )
    {
        var results = pool.Take(maxResults).ToList();
        var below = pool.Skip(maxResults).ToList();
        if (below.Count == 0)
            return results;

        var words = SearchWords.Telling(SearchWords.In(query));
        var held = new HashSet<Guid>();
        foreach (var documentType in documentTypes.Distinct())
        {
            var ofType = pool.Where(chunk => chunk.DocumentType == documentType).ToList();
            if (ofType.Count == 0)
                continue;

            // Two filings of one day are equally new.
            var newest = ofType.Max(chunk => chunk.ReportingDate);
            bool IsNewest(Chunk chunk) =>
                chunk.DocumentType == documentType && chunk.ReportingDate == newest;

            var shown = results.FirstOrDefault(IsNewest);
            if (shown != null)
            {
                held.Add(shown.Id);
                continue;
            }

            var replaced = Replaceable(results, held);
            if (replaced == null)
                return results;

            var needed = Math.Max(
                SearchWords.CountHeld(words, replaced.Content),
                (words.Count + 1) / 2
            );
            var passage = below
                .Where(IsNewest)
                .FirstOrDefault(chunk =>
                    needed > 0 && SearchWords.CountHeld(words, chunk.Content) >= needed
                );
            if (passage == null)
                continue;

            results.Remove(replaced);
            results.Add(passage);
            held.Add(passage.Id);
        }
        return results;
    }

    // The lowest result whose filing keeps another one, else the lowest. The best result and the
    // newest filings already shown always stay.
    private static Chunk Replaceable(List<Chunk> results, HashSet<Guid> held)
    {
        var candidates = results.Skip(1).Where(chunk => !held.Contains(chunk.Id)).ToList();
        return candidates.LastOrDefault(chunk =>
                results.Count(other => other.DocumentId == chunk.DocumentId) > 1
            ) ?? candidates.LastOrDefault();
    }
}
