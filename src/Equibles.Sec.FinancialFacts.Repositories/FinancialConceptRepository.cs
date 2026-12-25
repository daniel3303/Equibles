using System.Collections.Concurrent;
using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class FinancialConceptRepository : BaseRepository<FinancialConcept>
{
    // The pairs read together so far, null where no concept is stored.
    private readonly Dictionary<(FactTaxonomy Taxonomy, string Tag), ConceptKey> _read = [];
    private ConcurrentDictionary<(FactTaxonomy Taxonomy, string Tag), byte> _askedTogether;

    public FinancialConceptRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>
    /// Concepts whose taxonomy and tag fall within the given sets. The caller
    /// narrows further to exact (taxonomy, tag) pairs in memory — bounding the
    /// result to the concepts actually present in the payload being imported.
    /// </summary>
    public IQueryable<FinancialConcept> GetMatching(
        IReadOnlyCollection<FactTaxonomy> taxonomies,
        IReadOnlyCollection<string> tags
    )
    {
        return GetAll().Where(c => taxonomies.Contains(c.Taxonomy) && tags.Contains(c.Tag));
    }

    /// <summary>
    /// The keys of <see cref="GetMatching"/>'s concepts, for a reader whose tags are fixed in code. Between
    /// <see cref="ReadTogether"/> and its end they come from one read for every such reader.
    /// </summary>
    public async Task<List<ConceptKey>> Resolve(
        IReadOnlyCollection<FactTaxonomy> taxonomies,
        IReadOnlyCollection<string> tags,
        CancellationToken cancellationToken = default
    )
    {
        if (_askedTogether is not { } asked)
            return await ReadKeys(taxonomies, tags, cancellationToken);

        var pairs = taxonomies
            .SelectMany(taxonomy => tags.Select(tag => (Taxonomy: taxonomy, Tag: tag)))
            .Distinct()
            .ToList();
        if (!pairs.TrueForAll(_read.ContainsKey))
        {
            foreach (var pair in pairs)
                asked.TryAdd(pair, 0);
            var unread = asked.Keys.Where(pair => !_read.ContainsKey(pair)).ToList();
            var stored = (
                await ReadKeys(
                    unread.Select(pair => pair.Taxonomy).Distinct().ToList(),
                    unread.Select(pair => pair.Tag).Distinct().ToList(),
                    cancellationToken
                )
            ).ToDictionary(key => (key.Taxonomy, key.Tag));
            foreach (var pair in unread)
                _read[pair] = stored.GetValueOrDefault(pair);
        }
        return pairs.Select(pair => _read[pair]).OfType<ConceptKey>().ToList();
    }

    /// <summary>
    /// Until the result is disposed, the first <see cref="Resolve"/> also reads every pair in <paramref name="asked"/>, and
    /// the later ones ask the database only for a pair not read yet. For a page whose readers look up the same tags for
    /// every company: its builds share one collection, which fills itself. It holds only questions; an answer, a concept
    /// not stored yet included, ends with this repository.
    /// </summary>
    public IDisposable ReadTogether(
        ConcurrentDictionary<(FactTaxonomy Taxonomy, string Tag), byte> asked
    )
    {
        _askedTogether = asked;
        return new Together(this);
    }

    /// <summary>
    /// The concepts a query of this repository holds, with what a page shows for them, for a reader that needs more than
    /// <see cref="Resolve"/>'s keys or finds its lines another way than by their exact tags.
    /// </summary>
    public Task<List<DescribedConcept>> Describe(
        IQueryable<FinancialConcept> concepts,
        CancellationToken cancellationToken = default
    ) =>
        concepts
            .Select(c => new DescribedConcept(
                new ConceptKey(c.Id, c.Taxonomy, c.Tag),
                c.Label,
                c.Description,
                c.Balance
            ))
            .ToListAsync(cancellationToken);

    private Task<List<ConceptKey>> ReadKeys(
        IReadOnlyCollection<FactTaxonomy> taxonomies,
        IReadOnlyCollection<string> tags,
        CancellationToken cancellationToken
    ) =>
        GetMatching(taxonomies, tags)
            .Select(c => new ConceptKey(c.Id, c.Taxonomy, c.Tag))
            .ToListAsync(cancellationToken);

    private sealed class Together(FinancialConceptRepository repository) : IDisposable
    {
        public void Dispose() => repository._askedTogether = null;
    }
}
