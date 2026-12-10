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
        IEnumerable<IStandInFactSource> sources = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null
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
                cancellationToken,
                financialConceptCalculationRepository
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

    // The sums of the standard lines each report states the balance in by type (ReportedParts.Sums), with what the
    // rule refuses a report on: which reports store anchors at all, and the company lines each anchors to a type, to
    // the alias's IFRS lines or under a wider liability.
    private static async Task<List<FinancialFact>> LoadPartSums(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken,
        FinancialConceptCalculationRepository financialConceptCalculationRepository
    )
    {
        if (issuerIds.Count == 0)
            return [];
        var sums = await LoadTypeSums(
            standIn,
            financialFactRepository,
            financialConceptRepository,
            financialConceptAnchorRepository,
            issuerIds,
            cancellationToken
        );
        if (
            financialConceptCalculationRepository == null
            || standIn.Parts.CalculationParentIfrsTags.Count == 0
        )
            return sums;

        // A calculation sum only fills a balance date the types leave empty.
        var stated = sums.Select(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit)).ToHashSet();
        var calculated = await LoadCalculatedSums(
            standIn,
            financialFactRepository,
            financialConceptRepository,
            financialConceptAnchorRepository,
            financialConceptCalculationRepository,
            issuerIds,
            cancellationToken
        );
        sums.AddRange(
            calculated.Where(f => !stated.Contains((f.EquityIssuerId, f.PeriodEnd, f.Unit)))
        );
        return sums;
    }

    private static async Task<List<FinancialFact>> LoadTypeSums(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        FinancialConceptAliases.TryResolve(standIn.Alias, out var family);
        var parts = standIn.Parts;
        var totalTags = family
            .Where(r => r.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(r => r.Tag)
            .ToList();
        var readTags = parts
            .IfrsTags.Concat(parts.CeilingIfrsTags)
            .Concat(parts.RefusingIfrsTags)
            .Concat(parts.ZeroRefusingIfrsTags)
            .Distinct()
            .ToList();
        var anchorTags = parts
            .IfrsTags.Concat(totalTags)
            .Concat(parts.WiderLiabilityTags)
            .Distinct()
            .ToList();
        var ifrsConcepts = await financialConceptRepository
            .GetAll()
            .Where(c =>
                c.Taxonomy == FactTaxonomy.IfrsFull
                && (readTags.Contains(c.Tag) || anchorTags.Contains(c.Tag))
            )
            .Select(c => new { c.Id, c.Tag })
            .ToListAsync(cancellationToken);
        var tagById = ifrsConcepts
            .Where(c => readTags.Contains(c.Tag))
            .ToDictionary(c => c.Id, c => c.Tag);
        if (!tagById.Values.Any(parts.IfrsTags.Contains))
            return [];
        var readIds = tagById.Keys.ToList();
        var facts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f => f.DocumentId != null && readIds.Contains(f.FinancialConceptId))
            // Read only: a stand-in is a copy, and a reader of many issuers in one scope would hold every fact.
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var documentIds = facts.Select(f => f.DocumentId.Value).Distinct().ToList();
        // Any anchor counts as the report storing them: Wolters Kluwer's 2025 report anchors only its deferred income.
        var anchoredDocuments = (
            await financialConceptAnchorRepository
                .GetAll()
                .Where(a => documentIds.Contains(a.DocumentId))
                .Select(a => a.DocumentId)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var anchorTagById = ifrsConcepts
            .Where(c => anchorTags.Contains(c.Tag))
            .ToDictionary(c => c.Id, c => c.Tag);
        var anchorIds = anchorTagById.Keys.ToList();
        var anchors = await financialConceptAnchorRepository
            .GetAll()
            .Where(a => documentIds.Contains(a.DocumentId) && anchorIds.Contains(a.IfrsConceptId))
            .Select(a => new
            {
                a.DocumentId,
                a.FinancialConceptId,
                a.IfrsConceptId,
                a.IfrsIsWider,
                a.FinancialConcept.Tag,
                a.FinancialConcept.Label,
            })
            .ToListAsync(cancellationToken);
        var lines = anchors
            .GroupBy(a => (a.DocumentId, a.FinancialConceptId))
            .Select(g => new ReportedParts.AnchoredLine(
                g.Key.DocumentId,
                $"{g.First().Tag} {g.First().Label}",
                g.Where(a => a.IfrsIsWider).Select(a => anchorTagById[a.IfrsConceptId]).ToHashSet(),
                g.Where(a => !a.IfrsIsWider).Select(a => anchorTagById[a.IfrsConceptId]).ToHashSet()
            ))
            .ToList();
        return parts.Sums(facts, tagById, anchoredDocuments, lines, totalTags, standIn.ConceptId);
    }

    // The sums of the balance-sheet blocks that tie out (ReportedParts.CalculatedSums): the blocks of current liabilities,
    // the company lines in them, the lines anchored to debt and those under a wider liability, with the facts the rules
    // read.
    private static async Task<List<FinancialFact>> LoadCalculatedSums(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        FinancialConceptCalculationRepository financialConceptCalculationRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var issuers = issuerIds.ToList();
        FinancialConceptAliases.TryResolve(standIn.Alias, out var family);
        var parts = standIn.Parts;
        var totalTags = family
            .Where(r => r.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(r => r.Tag)
            .ToList();
        var debtTags = parts
            .IfrsTags.Concat(parts.RefusingIfrsTags)
            .Concat(totalTags)
            .Concat(parts.CalculationDebtIfrsTags)
            .Distinct()
            .ToList();
        var readTags = debtTags
            .Concat(parts.CalculationParentIfrsTags)
            .Concat(parts.CeilingIfrsTags)
            .Concat(parts.ZeroRefusingIfrsTags)
            .Distinct()
            .ToList();
        var ifrsConcepts = await financialConceptRepository
            .GetAll()
            .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull && readTags.Contains(c.Tag))
            .Select(c => new { c.Id, c.Tag })
            .ToListAsync(cancellationToken);
        var parentIds = ifrsConcepts
            .Where(c => parts.CalculationParentIfrsTags.Contains(c.Tag))
            .Select(c => c.Id)
            .ToList();
        var arcs = await financialConceptCalculationRepository
            .GetAll()
            .Where(c =>
                issuers.Contains(c.Document.EquityIssuerId) && parentIds.Contains(c.ParentConceptId)
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (arcs.Count == 0)
            return [];

        var blocks = CalculationBlock.From(arcs);
        var documentIds = arcs.Select(c => c.DocumentId).Distinct().ToList();
        var blockConceptIds = arcs.SelectMany(c => new[] { c.ParentConceptId, c.ChildConceptId })
            .Distinct()
            .ToList();
        var blockIfrs = await financialConceptRepository
            .GetAll()
            .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull && blockConceptIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Tag })
            .ToListAsync(cancellationToken);
        var tagById = ifrsConcepts
            .Concat(blockIfrs)
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.First().Tag);
        var debtIfrsIds = ifrsConcepts
            .Where(c => debtTags.Contains(c.Tag))
            .Select(c => c.Id)
            .ToList();
        // A company line anchored to debt anywhere in a report is debt the block must hold (rule f).
        var debtLineIds = await financialConceptAnchorRepository
            .GetAll()
            .Where(a => documentIds.Contains(a.DocumentId) && debtIfrsIds.Contains(a.IfrsConceptId))
            .Select(a => a.FinancialConceptId)
            .Distinct()
            .ToListAsync(cancellationToken);
        // A company line under a wider liability anywhere in a report may be named for debt the blocks leave out.
        var widerTags = parts.WiderLiabilityTags.ToList();
        var widerLineIds = await financialConceptAnchorRepository
            .GetAll()
            .Where(a =>
                documentIds.Contains(a.DocumentId)
                && a.IfrsIsWider
                && a.IfrsConcept.Taxonomy == FactTaxonomy.IfrsFull
                && widerTags.Contains(a.IfrsConcept.Tag)
            )
            .Select(a => a.FinancialConceptId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var companyIds = blockConceptIds
            .Where(id => !tagById.ContainsKey(id))
            .Concat(debtLineIds)
            .Concat(widerLineIds)
            .Distinct()
            .ToList();
        var anchors = await financialConceptAnchorRepository
            .GetAll()
            .Where(a =>
                documentIds.Contains(a.DocumentId) && companyIds.Contains(a.FinancialConceptId)
            )
            .Select(a => new
            {
                a.DocumentId,
                a.FinancialConceptId,
                IfrsTag = a.IfrsConcept.Tag,
                a.IfrsIsWider,
                a.FinancialConcept.Tag,
                a.FinancialConcept.Label,
            })
            .ToListAsync(cancellationToken);
        var lines = anchors
            .GroupBy(a => (a.DocumentId, a.FinancialConceptId))
            .Select(g => new ReportedParts.AnchoredLine(
                g.Key.DocumentId,
                $"{g.First().Tag} {g.First().Label}",
                g.Where(a => a.IfrsIsWider).Select(a => a.IfrsTag).ToHashSet(),
                g.Where(a => !a.IfrsIsWider).Select(a => a.IfrsTag).ToHashSet(),
                g.Key.FinancialConceptId
            ))
            .ToList();
        // A block child no anchor names is a company line anchored nowhere: its name still counts for debt.
        var anchoredLines = lines.Select(l => (l.DocumentId, l.ConceptId)).ToHashSet();
        var unanchored = arcs.SelectMany(c =>
                new[] { c.ParentConceptId, c.ChildConceptId }
                    .Where(id => !tagById.ContainsKey(id))
                    .Select(id => (c.DocumentId, ConceptId: id))
            )
            .Distinct()
            .Where(line => !anchoredLines.Contains(line))
            .ToList();
        if (unanchored.Count > 0)
        {
            var unanchoredIds = unanchored.Select(line => line.ConceptId).Distinct().ToList();
            var names = await financialConceptRepository
                .GetAll()
                .Where(c => unanchoredIds.Contains(c.Id))
                .Select(c => new
                {
                    c.Id,
                    c.Tag,
                    c.Label,
                })
                .ToDictionaryAsync(c => c.Id, c => c.Tag + " " + c.Label, cancellationToken);
            lines.AddRange(
                unanchored.Select(line => new ReportedParts.AnchoredLine(
                    line.DocumentId,
                    names.GetValueOrDefault(line.ConceptId),
                    new HashSet<string>(),
                    new HashSet<string>(),
                    line.ConceptId
                ))
            );
        }

        var readIds = tagById
            .Where(pair => readTags.Contains(pair.Value))
            .Select(pair => pair.Key)
            .Concat(blockConceptIds)
            .Concat(debtLineIds)
            .Concat(widerLineIds)
            .Distinct()
            .ToList();
        var facts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f => f.DocumentId != null && readIds.Contains(f.FinancialConceptId))
            // Read only: a stand-in is a copy, and a reader of many issuers in one scope would hold every fact.
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var factDocumentIds = facts.Select(f => f.DocumentId).OfType<Guid>().Distinct().ToList();
        // Any anchor counts as the report storing them, as in the by-type sums.
        var anchoredDocuments = (
            await financialConceptAnchorRepository
                .GetAll()
                .Where(a => factDocumentIds.Contains(a.DocumentId))
                .Select(a => a.DocumentId)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        return parts.CalculatedSums(
            facts,
            tagById,
            anchoredDocuments,
            blocks,
            lines,
            totalTags,
            standIn.ConceptId
        );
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
        IEnumerable<IStandInFactSource> sources = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null
    )
    {
        var history = await Load(
            standIn,
            financialFactRepository,
            financialConceptRepository,
            financialConceptAnchorRepository,
            [issuerId],
            cancellationToken,
            sources,
            financialConceptCalculationRepository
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
