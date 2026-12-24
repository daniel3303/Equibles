using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// An issuer's depreciation and amortization as <see cref="DepreciationTotal"/> folds its whole
/// history. One loader for the fact tools, the statement tool, the web tab and a host's own
/// readers, so a period reads one figure on every surface.
/// </summary>
public static class DepreciationTotalFacts
{
    /// <summary>
    /// The folded consolidated facts of every issuer asked for, the pick priority that goes with
    /// them, and the concepts the fold told apart.
    /// </summary>
    public sealed record History(
        List<FinancialFact> Facts,
        Dictionary<Guid, int> Priority,
        DepreciationTotal.Concepts Concepts
    );

    /// <summary>
    /// The folded history. With <paramref name="financialConceptAnchorRepository"/> a fiscal year with
    /// no other figure reads the sum of the filer's own anchored lines (<see cref="LoadReportedSums"/>);
    /// a host without the anchor tables passes none and reads without them. The sums the issuers' own cash-flow
    /// statements present are read either way (<see cref="PresentedDepreciationParts"/>). With
    /// <paramref name="financialConceptCalculationRepository"/> a year those lines leave empty reads the sum its
    /// report's calculation arcs prove (<see cref="CalculatedDepreciationParts"/>).
    /// </summary>
    public static async Task<History> Load(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default,
        FinancialConceptAnchorRepository financialConceptAnchorRepository = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null
    )
    {
        var reportedSums =
            financialConceptAnchorRepository == null
                ? await LoadPresentedSums(
                    financialFactRepository,
                    financialConceptRepository,
                    issuerIds,
                    cancellationToken
                )
                : await LoadReportedSums(
                    financialFactRepository,
                    financialConceptRepository,
                    financialConceptAnchorRepository,
                    issuerIds,
                    cancellationToken,
                    financialConceptCalculationRepository
                );
        FinancialConceptAliases.TryResolve(DepreciationTotal.Alias, out var family);
        var familyIndex = family
            .Select((reference, index) => (reference, index))
            .ToDictionary(
                item => (item.reference.Taxonomy, item.reference.Tag),
                item => item.index
            );
        var refs = family.Concat(DepreciationTotal.PartRefs).ToList();
        var pairs = refs.Select(r => (r.Taxonomy, r.Tag)).ToHashSet();

        // GetMatching returns the taxonomy x tag cross product; narrow to the exact pairs.
        var concepts = (
            await financialConceptRepository
                .GetMatching(
                    refs.Select(r => r.Taxonomy).Distinct().ToList(),
                    refs.Select(r => r.Tag).Distinct().ToList()
                )
                .Select(c => new
                {
                    c.Id,
                    c.Taxonomy,
                    c.Tag,
                })
                .ToListAsync(cancellationToken)
        ).Where(c => pairs.Contains((c.Taxonomy, c.Tag))).ToList();
        var roles = new DepreciationTotal.Concepts(concepts.Select(c => (c.Id, c.Taxonomy, c.Tag)));
        var familyPriority = concepts
            .Where(c => familyIndex.ContainsKey((c.Taxonomy, c.Tag)))
            .ToDictionary(c => c.Id, c => familyIndex[(c.Taxonomy, c.Tag)]);
        var conceptIds = concepts.Select(c => c.Id).ToList();

        var facts =
            conceptIds.Count == 0
                ? []
                : await financialFactRepository
                    .GetConsolidatedByIssuerIds(issuerIds)
                    .Where(f => conceptIds.Contains(f.FinancialConceptId))
                    .ToListAsync(cancellationToken);

        var priority = new Dictionary<Guid, int>(familyPriority);
        var folded = new List<FinancialFact>();
        var factsByIssuer = facts.ToLookup(f => f.EquityIssuerId);
        var sumsByIssuer = reportedSums.ToLookup(f => f.EquityIssuerId);
        foreach (
            var issuerId in factsByIssuer
                .Select(g => g.Key)
                .Concat(sumsByIssuer.Select(g => g.Key))
                .Distinct()
        )
        {
            var issuer = factsByIssuer[issuerId];
            var (issuerFacts, issuerPriority) = DepreciationTotal.Fold(
                issuer.Where(f => familyPriority.ContainsKey(f.FinancialConceptId)).ToList(),
                issuer.Where(f => roles.IsPart(f.FinancialConceptId)).ToList(),
                roles,
                familyPriority,
                [.. sumsByIssuer[issuerId]]
            );
            folded.AddRange(issuerFacts);
            foreach (var (conceptId, rank) in issuerPriority)
                priority.TryAdd(conceptId, rank);
        }
        return new History(folded, priority, roles);
    }

    /// <summary>
    /// The sums of the depreciation and amortization the issuers state only in their own anchored
    /// lines (<see cref="ReportedDepreciationParts.Sums"/>), and those their cash-flow statements present
    /// (<see cref="PresentedDepreciationParts.Sums"/>), for a reader that folds the alias itself to pass to
    /// <see cref="DepreciationTotal.Fold"/>.
    /// </summary>
    public static async Task<List<FinancialFact>> LoadReportedSums(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null
    )
    {
        if (issuerIds.Count == 0)
            return [];
        var (sums, restated) = await LoadAnchoredLineSums(
            financialFactRepository,
            financialConceptRepository,
            financialConceptAnchorRepository,
            issuerIds,
            cancellationToken
        );
        var presented = await LoadPresentedSums(
            financialFactRepository,
            financialConceptRepository,
            issuerIds,
            cancellationToken
        );
        if (financialConceptCalculationRepository == null)
            return [.. sums, .. presented];

        // A calculation sum only fills a period the anchored lines leave empty, and never one they refuse because the
        // company changed what it adds back.
        var stated = sums.Select(PeriodOf).Concat(restated).ToHashSet();
        var calculated = await LoadCalculatedSums(
            financialFactRepository,
            financialConceptRepository,
            financialConceptAnchorRepository,
            financialConceptCalculationRepository,
            issuerIds,
            cancellationToken
        );
        sums.AddRange(calculated.Where(f => !stated.Contains(PeriodOf(f))));
        return [.. sums, .. presented];
    }

    // The sums the issuers' cash-flow statements present. Only the filings that state both parts of a period without a
    // true total have their statements read, since a statement's payload is large.
    private static async Task<List<FinancialFact>> LoadPresentedSums(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return [];
        FinancialConceptAliases.TryResolve(DepreciationTotal.Alias, out var family);
        var totalTags = family
            .Where(r => r.Taxonomy == FactTaxonomy.UsGaap)
            .Select(r => r.Tag)
            .ToHashSet();
        var tags = totalTags
            .Concat(PresentedDepreciationParts.DepreciationTags)
            .Concat(PresentedDepreciationParts.AmortizationTags)
            .ToList();
        var tagById = await financialConceptRepository
            .GetAll()
            .Where(c => c.Taxonomy == FactTaxonomy.UsGaap && tags.Contains(c.Tag))
            .ToDictionaryAsync(c => c.Id, c => c.Tag, cancellationToken);
        var conceptIds = tagById.Keys.ToList();
        var facts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId) && f.PeriodType == FactPeriodType.Duration
            )
            // Read only: a sum is a copy, and a reader of many issuers would hold every fact.
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var issuers = facts
            .GroupBy(f => f.EquityIssuerId)
            .Select(issuer =>
            {
                var byRole = issuer.ToLookup(f =>
                    totalTags.Contains(tagById[f.FinancialConceptId])
                );
                return (
                    IssuerId: issuer.Key,
                    Parts: byRole[false].ToList(),
                    Totals: byRole[true].ToList()
                );
            })
            .ToList();
        var accessions = issuers
            .SelectMany(issuer =>
                PresentedDepreciationParts.AccessionsToRead(issuer.Parts, issuer.Totals, tagById)
            )
            .Distinct()
            .ToList();
        if (accessions.Count == 0)
            return [];
        var statements = (
            await AnchoredStandInFacts.LoadStatements(
                financialFactRepository,
                issuerIds,
                ReportedStatementKind.CashFlow,
                accessions,
                cancellationToken
            )
        ).ToLookup(s => (s.EquityIssuerId, s.AccessionNumber), s => (s.Payload, s.Scale));
        return issuers
            .SelectMany(issuer =>
                PresentedDepreciationParts.Sums(
                    issuer.Parts,
                    issuer.Totals,
                    tagById,
                    accession => statements[(issuer.IssuerId, accession)]
                )
            )
            .ToList();
    }

    private static (Guid IssuerId, DateOnly Start, DateOnly End, string Unit) PeriodOf(
        FinancialFact fact
    ) => (fact.EquityIssuerId, fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    private static async Task<(
        List<FinancialFact> Sums,
        List<(Guid IssuerId, DateOnly Start, DateOnly End, string Unit)> Restated
    )> LoadAnchoredLineSums(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var treeTags = ReportedDepreciationParts.TreeTags.ToList();
        var statementTags = ReportedDepreciationParts.StatementTags.ToList();
        var ifrsConcepts = await financialConceptRepository
            .GetAll()
            .Where(c =>
                c.Taxonomy == FactTaxonomy.IfrsFull
                && (
                    treeTags.Contains(c.Tag)
                    || c.Tag.StartsWith(ReportedDepreciationParts.ImpairmentTagPrefix)
                    || statementTags.Contains(c.Tag)
                )
            )
            .Select(c => new { c.Id, c.Tag })
            .ToListAsync(cancellationToken);
        var tagById = ifrsConcepts.ToDictionary(c => c.Id, c => c.Tag);
        var ifrsIds = tagById.Keys.ToList();
        // A line counts in the report that anchors it: a company may anchor a line differently from
        // one year to the next.
        var anchors = await financialConceptAnchorRepository
            .GetAll()
            .Where(a =>
                issuerIds.Contains(a.Document.EquityIssuerId) && ifrsIds.Contains(a.IfrsConceptId)
            )
            .Select(a => new
            {
                a.DocumentId,
                a.FinancialConceptId,
                a.IfrsConceptId,
                a.IfrsIsWider,
            })
            .ToListAsync(cancellationToken);
        if (!anchors.Any(a => a.IfrsIsWider && treeTags.Contains(tagById[a.IfrsConceptId])))
            return ([], []);

        var anchoredIds = anchors.Select(a => a.FinancialConceptId).Distinct().ToList();
        var names = await financialConceptRepository
            .GetAll()
            .Where(c => anchoredIds.Contains(c.Id))
            .Select(c => new
            {
                c.Id,
                c.Tag,
                c.Label,
            })
            .ToDictionaryAsync(c => c.Id, c => c.Tag + " " + c.Label, cancellationToken);
        var anchoredLines = anchors
            .GroupBy(a => (a.DocumentId, a.FinancialConceptId))
            .Select(g => new ReportedDepreciationParts.Line(
                g.Key.DocumentId,
                g.Key.FinancialConceptId,
                names.GetValueOrDefault(g.Key.FinancialConceptId),
                g.Where(a => a.IfrsIsWider).Select(a => tagById[a.IfrsConceptId]).ToHashSet(),
                g.Where(a => !a.IfrsIsWider).Select(a => tagById[a.IfrsConceptId]).ToHashSet()
            ))
            .ToList();
        bool IsAddBackTag(string tag) =>
            treeTags.Contains(tag) || tag.StartsWith(ReportedDepreciationParts.ImpairmentTagPrefix);
        var lines = anchoredLines
            .Where(line => line.Under.Concat(line.Over).Any(IsAddBackTag))
            .ToList();
        var lineConceptIds = lines.Select(line => line.ConceptId).ToHashSet();
        var statementLines = anchoredLines.Where(ReportedDepreciationParts.BearsOnASum).ToList();
        var statementLineIds = statementLines.Select(line => line.ConceptId).ToHashSet();
        var statementTagById = ifrsConcepts
            .Where(c => statementTags.Contains(c.Tag))
            .ToDictionary(c => c.Id, c => c.Tag);

        FinancialConceptAliases.TryResolve(DepreciationTotal.Alias, out var family);
        // An IFRS add-back part tagged beside the company's own lines is part of the charge outside them; an expense
        // part only proves a sum plain (ReportedDepreciationParts.Statement).
        var statingRefs = family
            .Concat(
                DepreciationTotal.SumPartRefs.Where(r =>
                    r.Taxonomy == FactTaxonomy.IfrsFull
                    && ReportedDepreciationParts.TreeTags.Contains(r.Tag)
                )
            )
            .Concat(DepreciationTotal.ImpairmentPartRefs)
            .ToList();
        var statingPairs = statingRefs.Select(r => (r.Taxonomy, r.Tag)).ToHashSet();
        var statingIds = (
            await financialConceptRepository
                .GetMatching(
                    statingRefs.Select(r => r.Taxonomy).Distinct().ToList(),
                    statingRefs.Select(r => r.Tag).Distinct().ToList()
                )
                .Select(c => new
                {
                    c.Id,
                    c.Taxonomy,
                    c.Tag,
                })
                .ToListAsync(cancellationToken)
        ).Where(c => statingPairs.Contains((c.Taxonomy, c.Tag))).Select(c => c.Id).ToHashSet();
        var impairmentIds = ifrsConcepts
            .Where(c => ReportedDepreciationParts.IsAssetImpairmentTag(c.Tag))
            .Select(c => c.Id)
            .ToHashSet();
        var readIds = lineConceptIds
            .Concat(statingIds)
            .Concat(impairmentIds)
            .Concat(statementLineIds)
            .Concat(statementTagById.Keys)
            .Distinct()
            .ToList();
        // Every report of the issuers, not only those that anchor a line: a later report that restates a period
        // decides it, anchored or not.
        var reportFacts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f => f.DocumentId != null && readIds.Contains(f.FinancialConceptId))
            // Read only: a sum is a copy, and a reader of many issuers would hold every fact.
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return ReportedDepreciationParts.SumsAndRestated(
            lines,
            reportFacts.Where(f => lineConceptIds.Contains(f.FinancialConceptId)).ToList(),
            reportFacts.Where(f => statingIds.Contains(f.FinancialConceptId)).ToList(),
            reportFacts.Where(f => impairmentIds.Contains(f.FinancialConceptId)).ToList(),
            new ReportedDepreciationParts.Statement(
                statementLines,
                statementTagById,
                reportFacts
                    .Where(f =>
                        statementLineIds.Contains(f.FinancialConceptId)
                        || statementTagById.ContainsKey(f.FinancialConceptId)
                    )
                    .ToList()
            )
        );
    }

    // The sums of the calculation blocks that tie out (CalculatedDepreciationParts.Sums): the blocks that hold a part of
    // the charge, each block's whole arc set, and the facts, anchors and names the rules read.
    private static async Task<List<FinancialFact>> LoadCalculatedSums(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        FinancialConceptCalculationRepository financialConceptCalculationRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var issuers = issuerIds.ToList();
        var partTags = CalculatedDepreciationParts.IfrsPartTags.ToList();
        var companyPartTags = CalculatedDepreciationParts.CompanyPartTags.ToList();
        var statementTags = ReportedDepreciationParts.StatementTags.ToList();
        var ifrsConcepts = await financialConceptRepository
            .GetAll()
            .Where(c =>
                c.Taxonomy == FactTaxonomy.IfrsFull
                && (
                    partTags.Contains(c.Tag)
                    || companyPartTags.Contains(c.Tag)
                    || statementTags.Contains(c.Tag)
                )
            )
            .Select(c => new { c.Id, c.Tag })
            .ToListAsync(cancellationToken);
        var ifrsPartIds = ifrsConcepts
            .Where(c => partTags.Contains(c.Tag))
            .Select(c => c.Id)
            .ToList();
        var companyPartTagIds = ifrsConcepts
            .Where(c => companyPartTags.Contains(c.Tag))
            .Select(c => c.Id)
            .ToList();
        var companyCandidates = await financialConceptAnchorRepository
            .GetAll()
            .Where(a =>
                issuers.Contains(a.Document.EquityIssuerId)
                && a.IfrsIsWider
                && companyPartTagIds.Contains(a.IfrsConceptId)
            )
            .Select(a => a.FinancialConceptId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var candidateIds = ifrsPartIds.Concat(companyCandidates).Distinct().ToList();
        var blockKeys = await financialConceptCalculationRepository
            .GetByIssuerIds(issuerIds)
            .Where(c => candidateIds.Contains(c.ChildConceptId))
            .Select(c => new
            {
                c.DocumentId,
                c.Role,
                c.ParentConceptId,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (blockKeys.Count == 0)
            return [];

        var blockDocumentIds = blockKeys.Select(k => k.DocumentId).Distinct().ToList();
        var blockParentIds = blockKeys.Select(k => k.ParentConceptId).Distinct().ToList();
        var wanted = blockKeys.Select(k => (k.DocumentId, k.Role, k.ParentConceptId)).ToHashSet();
        var arcs = (
            await financialConceptCalculationRepository
                .GetAll()
                .Where(c =>
                    blockDocumentIds.Contains(c.DocumentId)
                    && blockParentIds.Contains(c.ParentConceptId)
                )
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        )
            .Where(c => wanted.Contains((c.DocumentId, c.Role, c.ParentConceptId)))
            .ToList();
        var blocks = CalculationBlock.From(arcs);
        var blockConceptIds = arcs.SelectMany(c => new[] { c.ParentConceptId, c.ChildConceptId })
            .Distinct()
            .ToList();

        var blockIfrs = await financialConceptRepository
            .GetAll()
            .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull && blockConceptIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Tag })
            .ToListAsync(cancellationToken);
        var ifrsTagById = ifrsConcepts
            .Concat(blockIfrs)
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.First().Tag);
        var companyIds = blockConceptIds.Where(id => !ifrsTagById.ContainsKey(id)).ToList();
        var anchors = await financialConceptAnchorRepository
            .GetAll()
            .Where(a =>
                blockDocumentIds.Contains(a.DocumentId) && companyIds.Contains(a.FinancialConceptId)
            )
            .Select(a => new
            {
                a.DocumentId,
                a.FinancialConceptId,
                a.IfrsConcept.Tag,
                a.IfrsIsWider,
            })
            .ToListAsync(cancellationToken);
        var names = await financialConceptRepository
            .GetAll()
            .Where(c => companyIds.Contains(c.Id))
            .Select(c => new
            {
                c.Id,
                c.Tag,
                c.Label,
            })
            .ToDictionaryAsync(c => c.Id, c => c.Tag + " " + c.Label, cancellationToken);
        var anchorsByLine = anchors.ToLookup(a => (a.DocumentId, a.FinancialConceptId));
        var lines = arcs.SelectMany(c =>
                new[] { c.ParentConceptId, c.ChildConceptId }
                    .Where(companyIds.Contains)
                    .Select(id => (c.DocumentId, ConceptId: id))
            )
            .Distinct()
            .Select(line => new ReportedDepreciationParts.Line(
                line.DocumentId,
                line.ConceptId,
                names.GetValueOrDefault(line.ConceptId),
                anchorsByLine[(line.DocumentId, line.ConceptId)]
                    .Where(a => a.IfrsIsWider)
                    .Select(a => a.Tag)
                    .ToHashSet(),
                anchorsByLine[(line.DocumentId, line.ConceptId)]
                    .Where(a => !a.IfrsIsWider)
                    .Select(a => a.Tag)
                    .ToHashSet()
            ))
            .ToList();

        // The alias and the lines that include impairment state the charge whole: a report that states one gives no sum.
        FinancialConceptAliases.TryResolve(DepreciationTotal.Alias, out var family);
        var statingRefs = family.Concat(DepreciationTotal.ImpairmentPartRefs).ToList();
        var statingPairs = statingRefs.Select(r => (r.Taxonomy, r.Tag)).ToHashSet();
        var statingIds = (
            await financialConceptRepository
                .GetMatching(
                    statingRefs.Select(r => r.Taxonomy).Distinct().ToList(),
                    statingRefs.Select(r => r.Tag).Distinct().ToList()
                )
                .Select(c => new
                {
                    c.Id,
                    c.Taxonomy,
                    c.Tag,
                })
                .ToListAsync(cancellationToken)
        ).Where(c => statingPairs.Contains((c.Taxonomy, c.Tag))).Select(c => c.Id).ToHashSet();
        // The company lines anchored under the expense, the impairment or the wider add-backs anywhere in the reports:
        // impairment a report states only in a note bears on whether a block's sum is plain.
        var statementTagIds = ifrsConcepts
            .Where(c => statementTags.Contains(c.Tag))
            .Select(c => c.Id)
            .ToList();
        var statementAnchors = await financialConceptAnchorRepository
            .GetAll()
            .Where(a =>
                issuers.Contains(a.Document.EquityIssuerId)
                && statementTagIds.Contains(a.IfrsConceptId)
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
        var statementLines = statementAnchors
            .GroupBy(a => (a.DocumentId, a.FinancialConceptId))
            .Select(g => new ReportedDepreciationParts.Line(
                g.Key.DocumentId,
                g.Key.FinancialConceptId,
                $"{g.First().Tag} {g.First().Label}",
                g.Where(a => a.IfrsIsWider).Select(a => a.IfrsTag).ToHashSet(),
                g.Where(a => !a.IfrsIsWider).Select(a => a.IfrsTag).ToHashSet()
            ))
            .Where(ReportedDepreciationParts.BearsOnASum)
            .ToList();
        var readIds = blockConceptIds
            .Concat(ifrsPartIds)
            .Concat(statementTagIds)
            .Concat(statingIds)
            .Concat(statementLines.Select(line => line.ConceptId))
            .Distinct()
            .ToList();
        var facts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f => f.DocumentId != null && readIds.Contains(f.FinancialConceptId))
            // Read only: a sum is a copy, and a reader of many issuers would hold every fact.
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return CalculatedDepreciationParts.Sums(
            blocks,
            ifrsTagById,
            lines,
            facts,
            statingIds,
            statementLines
        );
    }

    /// <summary>
    /// A statement's consolidated facts with the issuer's slices left out and the sums of
    /// <paramref name="fiscalYear"/> added (<see cref="DepreciationTotal.ForStatement"/>).
    /// </summary>
    public static async Task<List<FinancialFact>> ForStatement(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> statementFacts,
        int fiscalYear,
        CancellationToken cancellationToken = default,
        FinancialConceptAnchorRepository financialConceptAnchorRepository = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null
    )
    {
        var history = await Load(
            financialFactRepository,
            financialConceptRepository,
            [issuerId],
            cancellationToken,
            financialConceptAnchorRepository,
            financialConceptCalculationRepository
        );
        return DepreciationTotal.ForStatement(
            statementFacts,
            fiscalYear,
            history.Facts,
            history.Concepts
        );
    }
}
