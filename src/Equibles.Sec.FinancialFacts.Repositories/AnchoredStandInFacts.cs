using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// The stand-ins of the issuers asked for (<see cref="AnchoredStandIn"/>): one loader for the fact tools, the statement
/// tool, the web tab and a host's own readers, so a period reads one figure on every surface.
/// </summary>
public static class AnchoredStandInFacts
{
    /// <summary>
    /// The stand-ins the issuers' anchored lines give, and the stored ids of the alias's IFRS line that states the
    /// wider measure, which <see cref="AnchoredStandIn.Fold"/> relabels.
    /// </summary>
    public sealed record History(
        AnchoredStandIn StandIn,
        List<FinancialFact> StandIns,
        HashSet<Guid> CombinedConceptIds
    )
    {
        /// <summary>
        /// <see cref="AnchoredStandIn.Fold"/> one issuer at a time: <paramref name="family"/> is the alias's
        /// consolidated facts of any of the loaded issuers, each across its whole history, since a year's stand-in
        /// depends on the years the issuer states.
        /// </summary>
        public (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
            IReadOnlyCollection<FinancialFact> family,
            IReadOnlyDictionary<Guid, int> familyPriority
        )
        {
            var priority = new Dictionary<Guid, int>(familyPriority);
            var facts = new List<FinancialFact>();
            var familyByIssuer = family.ToLookup(f => f.EquityIssuerId);
            var standInsByIssuer = StandIns.ToLookup(f => f.EquityIssuerId);
            foreach (
                var issuerId in familyByIssuer
                    .Select(g => g.Key)
                    .Concat(standInsByIssuer.Select(g => g.Key))
                    .Distinct()
            )
            {
                var (issuerFacts, issuerPriority) = StandIn.Fold(
                    [.. familyByIssuer[issuerId]],
                    [.. standInsByIssuer[issuerId]],
                    familyPriority,
                    CombinedConceptIds
                );
                facts.AddRange(issuerFacts);
                foreach (var (conceptId, rank) in issuerPriority)
                    priority.TryAdd(conceptId, rank);
            }
            return (facts, priority);
        }
    }

    public static async Task<History> Load(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default,
        IEnumerable<IStandInFactSource> sources = null
    )
    {
        var stated = new List<FinancialFact>();
        foreach (var source in sources ?? [])
            stated.AddRange(await source.Read(standIn, issuerIds, cancellationToken));
        var anchored = standIn.ReadsAnchors
            ? await LoadAnchored(
                standIn,
                financialFactRepository,
                financialConceptRepository,
                financialConceptAnchorRepository,
                issuerIds,
                cancellationToken
            )
            : [];
        var summed = standIn.ReadsParts
            ? await LoadPartSums(
                standIn,
                financialFactRepository,
                financialConceptRepository,
                financialConceptAnchorRepository,
                issuerIds,
                cancellationToken
            )
            : [];
        var combinedConceptIds =
            standIn.CombinedIfrsTag == null
                ? []
                : (
                    await financialConceptRepository
                        .GetAll()
                        .Where(c =>
                            c.Taxonomy == FactTaxonomy.IfrsFull && c.Tag == standIn.CombinedIfrsTag
                        )
                        .Select(c => c.Id)
                        .ToListAsync(cancellationToken)
                ).ToHashSet();
        return new History(
            standIn,
            [.. standIn.FromAnchored(anchored), .. standIn.FromStated(stated), .. summed],
            combinedConceptIds
        );
    }

    // The sums of the standard lines each report states the balance in by type (ReportedParts.Sums). A report that
    // anchors a company line to a part or to the alias's IFRS lines states a part the sum would miss.
    private static async Task<List<FinancialFact>> LoadPartSums(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return [];
        FinancialConceptAliases.TryResolve(standIn.Alias, out var family);
        var partTags = standIn.Parts.IfrsTags.ToList();
        var anchorTags = partTags
            .Concat(family.Where(r => r.Taxonomy == FactTaxonomy.IfrsFull).Select(r => r.Tag))
            .Distinct()
            .ToList();
        var ifrsConcepts = await financialConceptRepository
            .GetAll()
            .Where(c =>
                c.Taxonomy == FactTaxonomy.IfrsFull
                && (anchorTags.Contains(c.Tag) || c.Tag == standIn.Parts.CeilingIfrsTag)
            )
            .Select(c => new { c.Id, c.Tag })
            .ToListAsync(cancellationToken);
        var tagById = ifrsConcepts
            .Where(c => partTags.Contains(c.Tag) || c.Tag == standIn.Parts.CeilingIfrsTag)
            .ToDictionary(c => c.Id, c => c.Tag);
        if (!tagById.Values.Any(partTags.Contains))
            return [];
        var anchorIds = ifrsConcepts
            .Where(c => anchorTags.Contains(c.Tag))
            .Select(c => c.Id)
            .ToList();
        var anchoredDocuments = (
            await financialConceptAnchorRepository
                .GetAll()
                .Where(a =>
                    issuerIds.Contains(a.Document.EquityIssuerId)
                    && anchorIds.Contains(a.IfrsConceptId)
                )
                .Select(a => a.DocumentId)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var readIds = tagById.Keys.ToList();
        var facts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f => f.DocumentId != null && readIds.Contains(f.FinancialConceptId))
            // Read only: a stand-in is a copy, and a reader of many issuers in one scope would hold every fact.
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return standIn.Parts.Sums(facts, tagById, anchoredDocuments, standIn.ConceptId);
    }

    // The consolidated facts of the company lines each report anchors under the definition's wider IFRS tag and over
    // its narrower one.
    private static async Task<List<FinancialFact>> LoadAnchored(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var ifrsTags = new[] { standIn.WiderIfrsTag, standIn.NarrowerIfrsTag };
        var ifrsConcepts = await financialConceptRepository
            .GetAll()
            .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull && ifrsTags.Contains(c.Tag))
            .Select(c => new { c.Id, c.Tag })
            .ToListAsync(cancellationToken);
        var widerIds = ifrsConcepts
            .Where(c => c.Tag == standIn.WiderIfrsTag)
            .Select(c => c.Id)
            .ToHashSet();
        var narrowerIds = ifrsConcepts
            .Where(c => c.Tag == standIn.NarrowerIfrsTag)
            .Select(c => c.Id)
            .ToHashSet();
        var anchorIfrsIds = ifrsConcepts.Select(c => c.Id).ToList();
        // A line qualifies in the report that anchors it, never by its name alone: company concepts are shared by
        // prefix and name across filers, and a company may anchor a line differently from one year to the next.
        var anchors = await financialConceptAnchorRepository
            .GetAll()
            .Where(a =>
                issuerIds.Contains(a.Document.EquityIssuerId)
                && anchorIfrsIds.Contains(a.IfrsConceptId)
            )
            .Select(a => new
            {
                a.DocumentId,
                a.FinancialConceptId,
                a.IfrsConceptId,
                a.IfrsIsWider,
            })
            .ToListAsync(cancellationToken);
        var lines = anchors
            .GroupBy(a => (a.DocumentId, a.FinancialConceptId))
            .Where(g =>
                g.Any(a => a.IfrsIsWider && widerIds.Contains(a.IfrsConceptId))
                && g.Any(a => !a.IfrsIsWider && narrowerIds.Contains(a.IfrsConceptId))
            )
            .Select(g => g.Key)
            .ToHashSet();
        if (lines.Count == 0)
            return [];

        var documentIds = lines.Select(line => (Guid?)line.DocumentId).Distinct().ToList();
        var conceptIds = lines.Select(line => line.FinancialConceptId).Distinct().ToList();
        var facts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f =>
                documentIds.Contains(f.DocumentId) && conceptIds.Contains(f.FinancialConceptId)
            )
            // Read only: a stand-in is a copy, and a reader of many issuers in one scope would hold every fact.
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return facts
            .Where(f =>
                f.DocumentId is { } documentId && lines.Contains((documentId, f.FinancialConceptId))
            )
            .ToList();
    }

    /// <summary>
    /// True when <see cref="Load"/> can give <paramref name="standIn"/> any figure: an anchored or summing definition
    /// needs the anchor repository, one that reads neither needs a host source.
    /// </summary>
    public static bool CanLoad(
        AnchoredStandIn standIn,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IEnumerable<IStandInFactSource> sources
    ) =>
        standIn.ReadsAnchors || standIn.ReadsParts
            ? financialConceptAnchorRepository != null
            : sources?.Any() == true;

    /// <summary>
    /// A statement's facts as the issuer's history folds them (<see cref="AnchoredStandIn.ForStatement"/>).
    /// </summary>
    public static async Task<List<FinancialFact>> ForStatement(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> statementFacts,
        int fiscalYear,
        CancellationToken cancellationToken = default,
        DateOnly? balanceSheetDate = null,
        IEnumerable<IStandInFactSource> sources = null
    )
    {
        var history = await Load(
            standIn,
            financialFactRepository,
            financialConceptRepository,
            financialConceptAnchorRepository,
            [issuerId],
            cancellationToken,
            sources
        );
        if (history.StandIns.Count == 0 && history.CombinedConceptIds.Count == 0)
            return [.. statementFacts];
        FinancialConceptAliases.TryResolve(standIn.Alias, out var family);
        var pairs = family.Select(r => (r.Taxonomy, r.Tag)).ToHashSet();
        var concepts = (
            await financialConceptRepository
                .GetMatching(
                    family.Select(r => r.Taxonomy).Distinct().ToList(),
                    family.Select(r => r.Tag).Distinct().ToList()
                )
                .Select(c => new
                {
                    c.Id,
                    c.Taxonomy,
                    c.Tag,
                })
                .ToListAsync(cancellationToken)
        ).Where(c => pairs.Contains((c.Taxonomy, c.Tag))).ToList();
        var priority = concepts.ToDictionary(
            c => c.Id,
            c => family.ToList().FindIndex(r => r.Taxonomy == c.Taxonomy && r.Tag == c.Tag)
        );
        var conceptIds = concepts.Select(c => c.Id).ToList();
        var familyFacts = await financialFactRepository
            .GetConsolidatedByIssuerIds([issuerId])
            .Where(f => conceptIds.Contains(f.FinancialConceptId))
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var (folded, _) = history.Fold(familyFacts, priority);
        return standIn.ForStatement(
            statementFacts,
            fiscalYear,
            folded,
            history.CombinedConceptIds,
            balanceSheetDate
        );
    }
}
