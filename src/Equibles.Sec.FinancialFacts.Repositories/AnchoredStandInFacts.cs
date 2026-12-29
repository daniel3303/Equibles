using System.Text.Json;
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
    /// The fiscal stamps a reader of one period asks for. A presented line or a reclassification date then reads only
    /// the statements of facts stamped with one of <see cref="FiscalYears"/> and one of <see cref="FiscalPeriods"/>:
    /// each period folds on its own (<see cref="AnchoredStandIn.Fold"/>), so those periods read the figures a
    /// whole-history load gives them, while a comparison of many issuers reads no other filing's statement.
    /// </summary>
    public sealed record FiscalStamps(
        IReadOnlyCollection<int> FiscalYears,
        IReadOnlyCollection<SecFiscalPeriod> FiscalPeriods
    )
    {
        internal bool Holds(FinancialFact fact) =>
            FiscalYears.Contains(fact.FiscalYear) && FiscalPeriods.Contains(fact.FiscalPeriod);
    }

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
        /// The alias's stored facts the fold leaves out (<see cref="AnchoredStandIn.DropsFigures"/>), with those that
        /// may not read a date they leave (<see cref="VacatedDebtDate"/>).
        /// </summary>
        public HashSet<AnchoredStandIn.FactKey> DroppedFacts { get; init; } = [];

        /// <summary>
        /// The parent's figures that replace a total (<see cref="OwnersSplit"/>), with that total's concept. They rank
        /// where it did: beside a total the filing also states in another currency, the filer's own currency settles
        /// the period (<see cref="SeriesUnits"/>), not the tag.
        /// </summary>
        public Dictionary<AnchoredStandIn.FactKey, Guid> Places { get; init; } = [];

        internal FinancialFact InItsPlace(FinancialFact fact) =>
            Places.TryGetValue(AnchoredStandIn.FactKey.Of(fact), out var conceptId)
                ? fact.InPlaceOf(conceptId, fact.FiscalYear, fact.FiscalPeriod)
                : fact;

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
                    CombinedConceptIds,
                    DroppedFacts
                );
                facts.AddRange(issuerFacts.Select(InItsPlace));
                foreach (var (conceptId, rank) in issuerPriority)
                    priority.TryAdd(conceptId, rank);
            }
            return (facts, priority);
        }
    }

    /// <summary>
    /// The stand-ins and drops of the issuers asked for. A date a figure leaves reads another by when it was filed, so a
    /// reader that shows figures as originally reported asks for them so (<paramref name="asOriginallyReported"/>).
    /// </summary>
    public static async Task<History> Load(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default,
        IEnumerable<IStandInFactSource> sources = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null,
        FiscalStamps stamps = null,
        bool asOriginallyReported = false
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
        // The alias's own figures that leave go first: a presented line fills the dates they leave empty.
        var (reclassified, debtDrops) = await LoadDrops(
            standIn,
            financialFactRepository,
            financialConceptRepository,
            issuerIds,
            stamps,
            since: null,
            // A reading as originally reported takes no evidence from a filing that came later.
            readsLaterFilings: !asOriginallyReported,
            cancellationToken
        );
        // A reclassification date keeps its presented figure, so only the dates the other drops leave are judged, each
        // without the figures the reclassification takes.
        var (refused, mayStandIn) = await LoadReplacements(
            standIn,
            financialFactRepository,
            financialConceptRepository,
            debtDrops,
            reclassified.Select(f => f.Id).ToHashSet(),
            stamps,
            asOriginallyReported,
            cancellationToken
        );
        var (splitDrops, places) = standIn.DropsSplits
            ? await LoadSplitDrops(
                standIn.Split,
                financialFactRepository,
                financialConceptRepository,
                issuerIds,
                cancellationToken
            )
            : ([], []);
        List<FinancialFact> droppedFacts = [.. reclassified, .. debtDrops, .. refused];
        // A debt figure leaves in every currency its filing states it in, while a split settles its own alone.
        var dropped = new HashSet<AnchoredStandIn.FactKey>(
            droppedFacts.Select(f => AnchoredStandIn.FactKey.Of(f) with { Unit = null }),
            AnchoredStandIn.FactKey.InItsCurrency
        );
        dropped.UnionWith(splitDrops.Select(AnchoredStandIn.FactKey.Of));
        var presented = standIn.ReadsPresented
            ? await LoadPresented(
                standIn,
                financialFactRepository,
                financialConceptRepository,
                issuerIds,
                stamps,
                droppedFacts.Select(f => f.Id).ToHashSet(),
                mayStandIn,
                cancellationToken
            )
            : [];
        var combinedConceptIds =
            standIn.CombinedIfrsTag == null
                ? []
                : (
                    await financialConceptRepository.Resolve(
                        [FactTaxonomy.IfrsFull],
                        [standIn.CombinedIfrsTag],
                        cancellationToken
                    )
                )
                    .Select(c => c.Id)
                    .ToHashSet();
        return new History(
            standIn,
            [
                .. standIn.FromAnchored(anchored),
                .. standIn.FromStated(stated),
                .. summed,
                .. standIn.FromPresented(presented),
            ],
            combinedConceptIds
        )
        {
            DroppedFacts = dropped,
            Places = places,
        };
    }

    /// <summary>
    /// The ids of the issuers' stored debt figures that state no debt of their date, for a reader that adds debt tags up
    /// itself instead of reading an alias (an enterprise value's debt): a figure below zero, a part tagged as the whole,
    /// and one a reclassification date's balance sheet does not present. Unlike <see cref="History.DroppedFacts"/> it
    /// leaves out a figure refused only as the alias's reading of a date another left (<see cref="VacatedDebtDate"/>):
    /// a current portion is not all of a date's short-term debt, yet it is a right leg beside the long-term debt.
    /// <paramref name="since"/> is the oldest period end the caller reads: each date is judged on its own figures alone,
    /// so a caller of recent dates opens none of the older balance sheets and gets the same answer for its own. Each
    /// figure is judged by its own filing alone, as the caller may value a past day a later filing was not yet known on.
    /// </summary>
    public static async Task<HashSet<Guid>> LoadDisprovedDebt(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        DateOnly? since = null,
        CancellationToken cancellationToken = default
    )
    {
        var disproved = new HashSet<Guid>();
        foreach (var standIn in AnchoredStandIns.All.Where(s => s.DebtSection != null))
        {
            var (reclassified, debtDrops) = await LoadDrops(
                // A part of the current debt is such a leg too, so only the long-term debt's parts are disproved.
                standIn.DebtSection == BalanceSheetDebtSection.Current
                    ? standIn with
                    {
                        FinanceLeaseTags = null,
                    }
                    : standIn,
                financialFactRepository,
                financialConceptRepository,
                issuerIds,
                stamps: null,
                since,
                readsLaterFilings: false,
                cancellationToken
            );
            disproved.UnionWith(reclassified.Concat(debtDrops).Select(f => f.Id));
        }
        return disproved;
    }

    // The totals and the parent's figures that leave where a payment is split (OwnersSplit), and the parent's figures that
    // take a total's place. An issuer's every period is read, whatever period the caller asks for: a year is judged with
    // its interim totals.
    private static async Task<(
        List<FinancialFact> Leaving,
        Dictionary<AnchoredStandIn.FactKey, Guid> Places
    )> LoadSplitDrops(
        OwnersSplit split,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return ([], []);
        var concepts = await financialConceptRepository.Resolve(
            [FactTaxonomy.IfrsFull],
            [split.TotalTag, split.ParentTag, split.MinoritiesTag],
            cancellationToken
        );
        var tagById = concepts.ToDictionary(c => c.Id, c => c.Tag);
        if (!tagById.ContainsValue(split.TotalTag) || !tagById.ContainsValue(split.ParentTag))
            return ([], []);
        var facts = (
            await financialFactRepository
                .GetConsolidatedByIssuerIds(issuerIds, concepts)
                .Where(f => f.PeriodType == FactPeriodType.Duration)
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        ).ToLookup(f => tagById[f.FinancialConceptId]);
        var totals = facts[split.TotalTag].ToList();
        var parents = facts[split.ParentTag].ToList();
        var leaving = OwnersSplit.Superseded(totals, parents, facts[split.MinoritiesTag]);
        // A parent's figure still on a period and currency whose total left is the one that replaces it.
        var left = leaving.ToHashSet();
        var replaced = totals
            .Where(left.Contains)
            .ToLookup(
                total => (total.EquityIssuerId, total.PeriodStart, total.PeriodEnd, total.Unit),
                total => total.FinancialConceptId
            );
        var places = new Dictionary<AnchoredStandIn.FactKey, Guid>(
            AnchoredStandIn.FactKey.InItsCurrency
        );
        foreach (var parent in parents.Where(parent => !left.Contains(parent)))
        {
            var total = replaced[
                (parent.EquityIssuerId, parent.PeriodStart, parent.PeriodEnd, parent.Unit)
            ];
            if (total.Any())
                places[AnchoredStandIn.FactKey.Of(parent)] = total.First();
        }
        return (leaving, places);
    }

    // The issuers' consolidated facts of the lines, from the oldest period end the caller reads or all of them without
    // one. Only the drops may read them so: they compare the figures of one date, while a stand-in reads across an
    // issuer's filings.
    private static IQueryable<FinancialFact> FactsSince(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<Guid> issuerIds,
        DateOnly? since,
        IReadOnlyCollection<ConceptKey> lines
    )
    {
        var facts = financialFactRepository.GetConsolidatedByIssuerIds(issuerIds, lines);
        return since is { } oldest ? facts.Where(f => f.PeriodEnd >= oldest) : facts;
    }

    // The alias's stored figures the definition disproves: those a reclassification date's balance sheet does not
    // present, then those below zero, a paired date's and the parts tagged as the whole. readsLaterFilings lets a later
    // filing's balance sheet judge a figure of a reclassification date whose own filing has none stored.
    private static async Task<(
        List<FinancialFact> Reclassified,
        List<FinancialFact> DebtDrops
    )> LoadDrops(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        FiscalStamps stamps,
        DateOnly? since,
        bool readsLaterFilings,
        CancellationToken cancellationToken
    )
    {
        var reclassified = standIn.DropsReclassified
            ? await LoadReclassifiedDrops(
                standIn,
                financialFactRepository,
                financialConceptRepository,
                issuerIds,
                stamps,
                since,
                readsLaterFilings,
                cancellationToken
            )
            : [];
        var debtDrops =
            standIn.DropsNegative
            || standIn.PairedReclassification != null
            || standIn.DropsUnpresentedParts
                ? await LoadDebtDrops(
                    standIn,
                    financialFactRepository,
                    financialConceptRepository,
                    issuerIds,
                    stamps,
                    since,
                    readsLaterFilings,
                    cancellationToken
                )
                : [];
        return (reclassified, debtDrops);
    }

    // The facts of the tags each filing's own statement presents as the alias's line (PresentedLine), in the periods
    // the alias's own lines leave empty, which are the only ones the fold fills: reading every filing's statement
    // for a comparison of many issuers would load them all. A figure the fold drops (droppedIds) leaves its period
    // empty, for a line mayStandIn allows there (VacatedDebtDate.KeepsVintage). With stamps, only the facts of those periods are judged (FiscalStamps). A figure within the statement's
    // rounding (PresentedLine.PrintedUnit) of a refusing tag's on the same date is that tag's, never the line's, and
    // one that holds only leases is no debt (PresentedLine.HoldsLeasesAlone).
    private static async Task<List<FinancialFact>> LoadPresented(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        FiscalStamps stamps,
        IReadOnlySet<Guid> droppedIds,
        Func<FinancialFact, bool> mayStandIn,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return [];
        var line = standIn.Presented;
        var leaseTags = line.LeaseTags is var (operating, finance)
            ? new[] { operating, finance }
            : [];
        var readTags = line
            .Tags.Concat(line.RefusingEqualTags)
            .Concat(leaseTags)
            .Distinct()
            .ToList();
        var concepts = await financialConceptRepository.Resolve(
            [FactTaxonomy.UsGaap],
            readTags,
            cancellationToken
        );
        var tagById = concepts.ToDictionary(c => c.Id, c => c.Tag);
        var lines = concepts.Where(c => line.Tags.Contains(c.Tag)).ToList();
        if (lines.Count == 0)
            return [];
        var candidateQuery = financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds, lines)
            .Where(f => f.PeriodType == standIn.PeriodType);
        if (stamps != null)
        {
            var years = stamps.FiscalYears.ToList();
            var periods = stamps.FiscalPeriods.ToList();
            candidateQuery = candidateQuery.Where(f =>
                years.Contains(f.FiscalYear) && periods.Contains(f.FiscalPeriod)
            );
        }
        var candidates = await candidateQuery
            // Read only: a stand-in is a copy, and a reader of many issuers in one scope would hold every fact.
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
            return [];

        var family = await FamilyConcepts(
            standIn.Alias,
            financialConceptRepository,
            cancellationToken
        );
        var stated = (
            await financialFactRepository
                .GetConsolidatedByIssuerIds(issuerIds, family)
                .Where(f => f.PeriodType == standIn.PeriodType)
                .Select(f => new
                {
                    f.Id,
                    f.EquityIssuerId,
                    f.PeriodEnd,
                    f.FiscalYear,
                    f.FiscalPeriod,
                })
                .ToListAsync(cancellationToken)
        ).Where(f => !droppedIds.Contains(f.Id)).ToList();
        var statedEnds = stated.Select(f => (f.EquityIssuerId, f.PeriodEnd)).ToHashSet();
        var statedPeriods = stated
            .Select(f => (f.EquityIssuerId, f.FiscalYear, f.FiscalPeriod))
            .ToHashSet();
        var open = candidates
            .Where(f =>
                !statedEnds.Contains((f.EquityIssuerId, f.PeriodEnd))
                && (
                    standIn.PeriodType == FactPeriodType.Instant
                    || !statedPeriods.Contains((f.EquityIssuerId, f.FiscalYear, f.FiscalPeriod))
                )
                && mayStandIn(f)
            )
            .ToList();
        if (open.Count == 0)
            return [];

        // A filing presents a tag as the line when one of its statements of the kind does and none holds it
        // otherwise, and a figure is the line's where that statement shows it.
        var filingStatements = await LoadStatements(
            financialFactRepository,
            issuerIds,
            line.Kind,
            open.Select(f => f.AccessionNumber).Distinct().ToList(),
            cancellationToken
        );
        var presented = open.Where(f =>
            {
                var tag = tagById[f.FinancialConceptId];
                var statements = filingStatements[(f.EquityIssuerId, f.AccessionNumber)]
                    .Select(statement =>
                        (statement, Presence: line.PresenceOf(statement.Payload, tag))
                    )
                    .ToList();
                return statements.All(s => s.Presence != PresentedLine.Presence.Refused)
                    && statements.Any(s =>
                        s.Presence == PresentedLine.Presence.Presented
                        && PresentedLine.Shows(s.statement.Payload, tag, f, s.statement.Scale)
                    );
            })
            .ToList();
        var refusingLines = concepts
            .Where(c => line.RefusingEqualTags.Contains(c.Tag) || leaseTags.Contains(c.Tag))
            .ToList();
        if (presented.Count == 0 || refusingLines.Count == 0)
            return presented;
        var refusing = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds, refusingLines)
            .Select(f => new FinancialFact
            {
                EquityIssuerId = f.EquityIssuerId,
                FinancialConceptId = f.FinancialConceptId,
                PeriodEnd = f.PeriodEnd,
                Unit = f.Unit,
                Value = f.Value,
            })
            .ToListAsync(cancellationToken);
        var leases = refusing.ToLookup(
            f => (f.EquityIssuerId, f.PeriodEnd, f.Unit, tagById[f.FinancialConceptId]),
            f => f.Value
        );
        return PresentedLine.WithoutEqualFigures(
            presented.Where(f =>
                !filingStatements[(f.EquityIssuerId, f.AccessionNumber)]
                    .Any(statement =>
                        line.HoldsLeasesAlone(
                            statement.Payload,
                            tagById[f.FinancialConceptId],
                            f.Value,
                            tag => leases[(f.EquityIssuerId, f.PeriodEnd, f.Unit, tag)],
                            PresentedLine.PrintedUnit(statement.Payload, statement.Scale)
                        )
                    )
            ),
            refusing.Where(f => line.RefusingEqualTags.Contains(tagById[f.FinancialConceptId])),
            f =>
                filingStatements[(f.EquityIssuerId, f.AccessionNumber)]
                    .Max(statement => PresentedLine.PrintedUnit(statement.Payload, statement.Scale))
        );
    }

    // The alias's figures a filing does not present on its balance sheet, on a date where one of them is a presented
    // figure plus the reclassified amount (AnchoredStandIn.UnpresentedOnReclassification): Chevron's DebtCurrent
    // (10,918M = 977M + 9,941M) and LongTermDebtCurrent leave, its ShortTermBorrowings stays. With stamps, only the
    // dates a fact of those periods ends on are judged, each with every figure of its date (FiscalStamps).
    private static async Task<List<FinancialFact>> LoadReclassifiedDrops(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        FiscalStamps stamps,
        DateOnly? since,
        bool readsLaterFilings,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return [];
        var reclassifiedLines = await financialConceptRepository.Resolve(
            [FactTaxonomy.UsGaap],
            [standIn.ReclassifiedTag],
            cancellationToken
        );
        if (reclassifiedLines.Count == 0)
            return [];
        // Filers tag the reclassified amount over the period that ends on the balance sheet date, so its end is the
        // date whatever its period type.
        var reclassified = (
            await FactsSince(financialFactRepository, issuerIds, since, reclassifiedLines)
                .Where(f => f.Value > 0m)
                .Select(f => new
                {
                    f.EquityIssuerId,
                    f.PeriodEnd,
                    f.Value,
                })
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToLookup(r => (r.EquityIssuerId, r.PeriodEnd), r => r.Value);
        var dates = reclassified.Select(r => r.Key).ToHashSet();
        if (dates.Count == 0)
            return [];

        var family = (
            await FamilyConcepts(standIn.Alias, financialConceptRepository, cancellationToken)
        )
            .Where(c => c.Taxonomy == FactTaxonomy.UsGaap)
            .ToList();
        var tagById = family.ToDictionary(c => c.Id, c => c.Tag);
        var issuers = dates.Select(d => d.EquityIssuerId).Distinct().ToList();
        var facts = (
            await FactsSince(financialFactRepository, issuers, since, family)
                .Where(f => f.PeriodType == FactPeriodType.Instant)
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        )
            .Where(f => dates.Contains((f.EquityIssuerId, f.PeriodEnd)))
            .ToList();
        if (stamps != null)
        {
            var asked = facts
                .Where(stamps.Holds)
                .Select(f => (f.EquityIssuerId, f.PeriodEnd))
                .ToHashSet();
            facts = facts.Where(f => asked.Contains((f.EquityIssuerId, f.PeriodEnd))).ToList();
        }
        if (facts.Count == 0)
            return [];
        var balanceSheets = await LoadStatements(
            financialFactRepository,
            issuers,
            ReportedStatementKind.BalanceSheet,
            facts.Select(f => f.AccessionNumber).Distinct().ToList(),
            cancellationToken
        );

        var dropped = AnchoredStandIn.UnpresentedOnReclassification(
            facts,
            fact => Presents(balanceSheets, tagById, fact),
            reclassified,
            readsLaterFilings
        );
        return facts.Where(f => dropped.Contains(AnchoredStandIn.FactKey.Of(f))).ToList();
    }

    // Whether a figure's own filing presents it on one of its balance sheets, or null where none of them was read.
    private static bool? Presents(
        ILookup<
            (Guid IssuerId, string AccessionNumber),
            (ReportedStatementPayload Payload, long Scale)
        > balanceSheets,
        IReadOnlyDictionary<Guid, string> tagById,
        FinancialFact fact
    ) =>
        balanceSheets.Contains((fact.EquityIssuerId, fact.AccessionNumber))
            ? balanceSheets[(fact.EquityIssuerId, fact.AccessionNumber)]
                .Any(statement =>
                    PresentedLine.Shows(
                        statement.Payload,
                        tagById[fact.FinancialConceptId],
                        fact,
                        statement.Scale
                    )
                )
            : null;

    // The alias's figures that leave beside a presented debt line (AnchoredStandIn.DropsNegative,
    // PairedReclassification, DropsUnpresentedParts): those below zero, those a paired reclassification date's balance
    // sheet does not present, and the parts tagged as the whole. Only a figure on a paired date, or under half of a debt
    // line or alias figure in its own unit on its date, is a suspect whose filing's balance sheet is read: a part is
    // under half of its line (AnchoredStandIn.UnpresentedParts), while any filer with current maturities states a
    // non-current figure just below its total. With stamps, only the dates of those periods are judged.
    private static async Task<List<FinancialFact>> LoadDebtDrops(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        FiscalStamps stamps,
        DateOnly? since,
        bool readsLaterFilings,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return [];
        var family = await FamilyConcepts(
            standIn.Alias,
            financialConceptRepository,
            cancellationToken
        );
        var tagById = family
            .Where(c => c.Taxonomy == FactTaxonomy.UsGaap)
            .ToDictionary(c => c.Id, c => c.Tag);
        var lineTags = standIn.Presented?.Tags ?? [];
        var leaseTags = standIn.FinanceLeaseTags ?? [];
        var refusingTags = standIn.Presented?.RefusingEqualTags ?? [];
        var readTags = lineTags.Concat(leaseTags).Concat(refusingTags).Distinct().ToList();
        var concepts = await financialConceptRepository.Resolve(
            [FactTaxonomy.UsGaap],
            readTags,
            cancellationToken
        );
        foreach (var concept in concepts.Where(c => lineTags.Contains(c.Tag)))
            tagById.TryAdd(concept.Id, concept.Tag);
        var readLines = family.Union(concepts.Where(c => lineTags.Contains(c.Tag))).ToList();

        // Read index-only: the figures alone pick the suspects. A definition that judges only the sign reads only the
        // figures below zero, all of them, since dropping one outside the asked periods changes none of theirs.
        var signOnly = standIn.PairedReclassification == null && !standIn.DropsUnpresentedParts;
        var read = FactsSince(financialFactRepository, issuerIds, since, readLines)
            .Where(f => f.PeriodType == FactPeriodType.Instant);
        if (signOnly)
            read = read.Where(f => f.Value < 0m);
        var rows = await read.Select(f => new
            {
                f.Id,
                f.EquityIssuerId,
                f.FinancialConceptId,
                f.PeriodEnd,
                f.Value,
                f.Unit,
                f.FiscalYear,
                f.FiscalPeriod,
            })
            .ToListAsync(cancellationToken);
        if (stamps != null && !signOnly)
        {
            var asked = rows.Where(f =>
                    stamps.FiscalYears.Contains(f.FiscalYear)
                    && stamps.FiscalPeriods.Contains(f.FiscalPeriod)
                )
                .Select(f => (f.EquityIssuerId, f.PeriodEnd))
                .ToHashSet();
            rows = rows.Where(f => asked.Contains((f.EquityIssuerId, f.PeriodEnd))).ToList();
        }
        var familySet = family.Select(c => c.Id).ToHashSet();
        var aliasRows = rows.Where(f => familySet.Contains(f.FinancialConceptId)).ToList();
        if (aliasRows.Count == 0)
            return [];

        var paired =
            standIn.PairedReclassification == null
                ? []
                : (
                    await LoadReclassifiedDrops(
                        standIn.PairedReclassification,
                        financialFactRepository,
                        financialConceptRepository,
                        issuerIds,
                        stamps,
                        since,
                        readsLaterFilings,
                        cancellationToken
                    )
                )
                    .Select(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit))
                    .ToHashSet();
        var largest = rows.ToLookup(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit), f => f.Value);
        var negative = standIn.DropsNegative
            ? aliasRows.Where(f => f.Value < 0m).Select(f => f.Id).ToHashSet()
            : [];
        var suspects = aliasRows
            .Where(f =>
                tagById.ContainsKey(f.FinancialConceptId)
                && f.Value >= 0m
                && (
                    paired.Contains((f.EquityIssuerId, f.PeriodEnd, f.Unit))
                    || (
                        standIn.DropsUnpresentedParts
                        && largest[(f.EquityIssuerId, f.PeriodEnd, f.Unit)]
                            .Any(v => v > 2m * f.Value)
                    )
                )
            )
            .Select(f => f.Id)
            .ToHashSet();
        if (negative.Count == 0 && suspects.Count == 0)
            return [];

        var loadIds = negative.Concat(suspects).ToHashSet();
        var issuers = aliasRows
            .Where(f => loadIds.Contains(f.Id))
            .Select(f => f.EquityIssuerId)
            .Distinct()
            .ToList();
        var suspectDates = aliasRows
            .Where(f => suspects.Contains(f.Id))
            .Select(f => (f.EquityIssuerId, f.PeriodEnd))
            .ToHashSet();
        var loaded = (
            await FactsSince(financialFactRepository, issuers, since, readLines)
                .Where(f => f.PeriodType == FactPeriodType.Instant)
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        )
            .Where(f =>
                loadIds.Contains(f.Id) || suspectDates.Contains((f.EquityIssuerId, f.PeriodEnd))
            )
            .ToList();
        var dropped = AnchoredStandIn.Negative(loaded.Where(f => negative.Contains(f.Id)));
        var judged = loaded.Where(f => suspects.Contains(f.Id)).ToList();
        if (judged.Count > 0)
        {
            bool IsPaired(FinancialFact fact) =>
                paired.Contains((fact.EquityIssuerId, fact.PeriodEnd, fact.Unit));
            var sheetFilings = judged
                .Concat(readsLaterFilings ? loaded.Where(IsPaired) : [])
                .Select(f => f.AccessionNumber)
                .Distinct()
                .ToList();
            var balanceSheets = await LoadStatements(
                financialFactRepository,
                issuers,
                ReportedStatementKind.BalanceSheet,
                sheetFilings,
                cancellationToken
            );
            var leaseRank = concepts
                .Where(c => leaseTags.Contains(c.Tag))
                .ToDictionary(c => c.Id, c => leaseTags.ToList().IndexOf(c.Tag));
            var otherLines = concepts
                .Where(c => leaseTags.Contains(c.Tag) || refusingTags.Contains(c.Tag))
                .ToList();
            var others = await FactsSince(financialFactRepository, issuers, since, otherLines)
                .Where(f => f.PeriodType == FactPeriodType.Instant)
                .Select(f => new
                {
                    f.EquityIssuerId,
                    f.FinancialConceptId,
                    f.PeriodEnd,
                    f.Value,
                    f.Unit,
                    f.FiledDate,
                })
                .ToListAsync(cancellationToken);
            // A line's finance leases: the first tag in the definition's order the date states, its latest filing.
            var leases = others
                .Where(f => leaseRank.ContainsKey(f.FinancialConceptId))
                .GroupBy(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit))
                .ToDictionary(
                    g => g.Key,
                    g =>
                        g.OrderBy(f => leaseRank[f.FinancialConceptId])
                            .ThenByDescending(f => f.FiledDate)
                            .First()
                            .Value
                );
            var operatingLeases = others
                .Where(f => !leaseRank.ContainsKey(f.FinancialConceptId))
                .ToLookup(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit), f => f.Value);
            var otherTagById = concepts.ToDictionary(c => c.Id, c => c.Tag);
            var leasesByTag = others.ToLookup(
                f => (f.EquityIssuerId, f.PeriodEnd, f.Unit, otherTagById[f.FinancialConceptId]),
                f => f.Value
            );
            var lines = loaded.ToLookup(f =>
                (f.EquityIssuerId, f.AccessionNumber, f.PeriodEnd, f.Unit)
            );
            var lineOf = new Dictionary<AnchoredStandIn.FactKey, PresentedDebtLine>();
            PresentedDebtLine LineOf(FinancialFact fact)
            {
                var key = AnchoredStandIn.FactKey.Of(fact);
                if (!lineOf.TryGetValue(key, out var line))
                    lineOf[key] = line = DebtLineOf(
                        standIn,
                        balanceSheets[(fact.EquityIssuerId, fact.AccessionNumber)],
                        lines[
                            (fact.EquityIssuerId, fact.AccessionNumber, fact.PeriodEnd, fact.Unit)
                        ],
                        tagById,
                        operatingLeases[(fact.EquityIssuerId, fact.PeriodEnd, fact.Unit)],
                        tag => leasesByTag[(fact.EquityIssuerId, fact.PeriodEnd, fact.Unit, tag)]
                    );
                return line;
            }
            // The newest line a filing after the figure's presents for the same date.
            PresentedDebtLine LaterLineOf(FinancialFact fact) =>
                loaded
                    .Where(f =>
                        f.EquityIssuerId == fact.EquityIssuerId
                        && f.PeriodEnd == fact.PeriodEnd
                        && f.Unit == fact.Unit
                        && f.FiledDate > fact.FiledDate
                    )
                    .OrderByDescending(f => f.FiledDate)
                    .Select(LineOf)
                    .FirstOrDefault(line => line != null);
            bool? PresentsFact(FinancialFact fact) => Presents(balanceSheets, tagById, fact);
            var parts = AnchoredStandIn.UnpresentedOnPairedReclassification(
                judged,
                PresentsFact,
                LineOf,
                paired,
                readsLaterFilings ? LaterLineOf : null
            );
            if (standIn.DropsUnpresentedParts)
                parts.UnionWith(
                    AnchoredStandIn.UnpresentedParts(
                        judged,
                        PresentsFact,
                        LineOf,
                        fact =>
                            leases.TryGetValue(
                                (fact.EquityIssuerId, fact.PeriodEnd, fact.Unit),
                                out var value
                            )
                                ? value
                                : null,
                        fact => operatingLeases[(fact.EquityIssuerId, fact.PeriodEnd, fact.Unit)]
                    )
                );
            // Every copy of a part is on a suspect date, since the line or larger figure that made it one is there.
            dropped.UnionWith(parts);
            dropped.UnionWith(
                AnchoredStandIn.CopiesOf(
                    judged,
                    [.. judged.Where(f => parts.Contains(AnchoredStandIn.FactKey.Of(f)))],
                    PresentsFact
                )
            );
        }
        return loaded.Where(f => dropped.Contains(AnchoredStandIn.FactKey.Of(f))).ToList();
    }

    // What may read the dates the dropped figures leave (VacatedDebtDate): the alias's figures that may not, and the test
    // a presented line passes there. Only the filings that state a vacated date read their balance sheets. With stamps,
    // only the dates of those periods are judged (FiscalStamps).
    private static async Task<(
        List<FinancialFact> Refused,
        Func<FinancialFact, bool> MayStandIn
    )> LoadReplacements(
        AnchoredStandIn standIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<FinancialFact> droppedFacts,
        IReadOnlySet<Guid> reclassifiedIds,
        FiscalStamps stamps,
        bool asOriginallyReported,
        CancellationToken cancellationToken
    )
    {
        if (droppedFacts.Count == 0 || standIn.DebtSection is not { } section)
            return ([], _ => true);
        FinancialConceptAliases.TryResolve(standIn.Alias, out var chain);
        var priority = (
            await FamilyConcepts(standIn.Alias, financialConceptRepository, cancellationToken)
        ).ToDictionary(
            c => c.Id,
            c => chain.ToList().FindIndex(r => r.Taxonomy == c.Taxonomy && r.Tag == c.Tag)
        );
        var dates = droppedFacts.Select(f => (f.EquityIssuerId, f.PeriodEnd)).ToHashSet();
        var issuers = dates.Select(d => d.EquityIssuerId).Distinct().ToList();
        var periodEnds = dates.Select(d => d.PeriodEnd).Distinct().ToList();
        var familyIds = priority.Keys.ToList();
        var figures = (
            await financialFactRepository
                .GetConsolidatedByIssuerIds(issuers)
                .Where(f =>
                    familyIds.Contains(f.FinancialConceptId)
                    && periodEnds.Contains(f.PeriodEnd)
                    && f.PeriodType == FactPeriodType.Instant
                )
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        )
            .Where(f =>
                dates.Contains((f.EquityIssuerId, f.PeriodEnd)) && !reclassifiedIds.Contains(f.Id)
            )
            .ToList();
        if (stamps != null)
        {
            var asked = figures
                .Where(stamps.Holds)
                .Select(f => (f.EquityIssuerId, f.PeriodEnd))
                .ToHashSet();
            figures = figures.Where(f => asked.Contains((f.EquityIssuerId, f.PeriodEnd))).ToList();
        }
        var vacated = VacatedDebtDate.Of(
            figures,
            droppedFacts.Select(AnchoredStandIn.FactKey.Of).ToHashSet(),
            priority,
            asOriginallyReported
        );
        if (vacated.Count == 0)
            return ([], _ => true);
        var balanceSheets = await LoadStatements(
            financialFactRepository,
            issuers,
            ReportedStatementKind.BalanceSheet,
            vacated.SelectMany(date => date.AccessionNumbers).Distinct().ToList(),
            cancellationToken
        );
        // Statements that disagree on a date's debt prove nothing.
        (decimal Value, decimal Precision)? PresentedDebtOf(FinancialFact fact)
        {
            var presented = balanceSheets[(fact.EquityIssuerId, fact.AccessionNumber)]
                .Select(sheet =>
                    PresentedLine.DebtOn(
                        sheet.Payload,
                        section,
                        fact.PeriodEnd,
                        fact.Unit,
                        sheet.Scale
                    )
                )
                .OfType<(decimal Value, decimal Precision)>()
                .ToList();
            return presented.Select(debt => debt.Value).Distinct().Count() == 1
                ? presented[0]
                : null;
        }
        var byDate = vacated.ToDictionary(date => date.Key);
        return (
            vacated.SelectMany(date => date.Refused(PresentedDebtOf)).ToList(),
            candidate =>
                !byDate.TryGetValue((candidate.EquityIssuerId, candidate.PeriodEnd), out var date)
                || date.KeepsVintage(candidate, PresentedDebtOf)
        );
    }

    // The one debt line of the alias's section a figure's filing presents on its balance sheets for the figure's date and
    // unit, or null: the line must be the alias's own us-gaap rung or the definition's combined line, show the filing's
    // figure of that tag, and, combined, pass the presented line's own checks and differ from the operating lease
    // liability by more than the statement's rounding (PresentedLine.PrintedUnit) and hold more than leases
    // (PresentedLine.HoldsLeasesAlone). Statements that disagree give none.
    private static PresentedDebtLine DebtLineOf(
        AnchoredStandIn standIn,
        IEnumerable<(ReportedStatementPayload Payload, long Scale)> balanceSheets,
        IEnumerable<FinancialFact> filingFacts,
        IReadOnlyDictionary<Guid, string> tagById,
        IEnumerable<decimal> operatingLeases,
        Func<string, IEnumerable<decimal>> leasesOf
    )
    {
        var found = balanceSheets
            .Select(sheet =>
                DebtLineOn(
                    standIn,
                    sheet.Payload,
                    sheet.Scale,
                    filingFacts,
                    tagById,
                    operatingLeases,
                    leasesOf
                )
            )
            .Where(line => line != null)
            .ToList();
        return found.Select(line => (line.Tag, line.Value)).Distinct().Count() == 1
            ? found[0]
            : null;
    }

    // The one debt line one balance sheet presents in the alias's section (DebtLineOf), or null.
    private static PresentedDebtLine DebtLineOn(
        AnchoredStandIn standIn,
        ReportedStatementPayload payload,
        long scale,
        IEnumerable<FinancialFact> filingFacts,
        IReadOnlyDictionary<Guid, string> tagById,
        IEnumerable<decimal> operatingLeases,
        Func<string, IEnumerable<decimal>> leasesOf
    )
    {
        var tag = standIn.DebtSection is { } section
            ? PresentedLine.DebtConcept(payload, section)
            : null;
        if (tag == null)
            return null;
        var combined = standIn.Presented.Tags.Contains(tag);
        var isLine = combined
            ? standIn.Presented.PresenceOf(payload, tag) == PresentedLine.Presence.Presented
            : tagById.Values.Contains(tag);
        if (!isLine)
            return null;
        var shown = filingFacts
            .Where(f =>
                tagById.TryGetValue(f.FinancialConceptId, out var factTag)
                && factTag == tag
                && PresentedLine.Shows(payload, tag, f, scale)
            )
            .Select(f => f.Value)
            .Distinct()
            .ToList();
        if (shown.Count != 1)
            return null;
        var unit = PresentedLine.PrintedUnit(payload, scale);
        return
            combined
            && (
                operatingLeases.Any(value => Math.Abs(value - shown[0]) <= unit)
                || standIn.Presented.HoldsLeasesAlone(payload, tag, shown[0], leasesOf, unit)
            )
            ? null
            : new PresentedDebtLine(tag, shown[0], combined, unit);
    }

    // The primary statements of one kind the filings hold, parsed, with their money scale. One filing can be stored under
    // a company and its subsidiary, so a figure is judged on its own issuer's statements alone.
    internal static async Task<
        ILookup<
            (Guid IssuerId, string AccessionNumber),
            (ReportedStatementPayload Payload, long Scale)
        >
    > LoadStatements(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<Guid> issuerIds,
        ReportedStatementKind kind,
        List<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        var issuers = issuerIds.ToList();
        var statements = await financialFactRepository
            .GetReportedStatements()
            .OfTheCompany()
            .Where(s =>
                issuers.Contains(s.EquityIssuerId)
                && s.Kind == kind
                && !s.IsParenthetical
                && accessionNumbers.Contains(s.AccessionNumber)
            )
            .Select(s => new
            {
                s.EquityIssuerId,
                s.AccessionNumber,
                s.Payload,
                s.Scale,
            })
            .ToListAsync(cancellationToken);
        return statements
            .Where(s => !string.IsNullOrEmpty(s.Payload))
            .ToLookup(
                s => (s.EquityIssuerId, s.AccessionNumber),
                s => (JsonSerializer.Deserialize<ReportedStatementPayload>(s.Payload), s.Scale)
            );
    }

    // The stored concepts of the alias's own chain.
    private static async Task<List<ConceptKey>> FamilyConcepts(
        string alias,
        FinancialConceptRepository financialConceptRepository,
        CancellationToken cancellationToken
    )
    {
        FinancialConceptAliases.TryResolve(alias, out var family);
        var pairs = family.Select(r => (r.Taxonomy, r.Tag)).ToHashSet();
        var concepts = await financialConceptRepository.Resolve(
            family.Select(r => r.Taxonomy).Distinct().ToList(),
            family.Select(r => r.Tag).Distinct().ToList(),
            cancellationToken
        );
        return concepts.Where(c => pairs.Contains((c.Taxonomy, c.Tag))).ToList();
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
        var ifrsConcepts = await financialConceptRepository.Resolve(
            [FactTaxonomy.IfrsFull],
            readTags.Union(anchorTags).ToList(),
            cancellationToken
        );
        var readLines = ifrsConcepts.Where(c => readTags.Contains(c.Tag)).ToList();
        var tagById = readLines.ToDictionary(c => c.Id, c => c.Tag);
        if (!tagById.Values.Any(parts.IfrsTags.Contains))
            return [];
        var facts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds, readLines)
            .Where(f => f.DocumentId != null)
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
        FinancialConceptAliases.TryResolve(standIn.Alias, out var family);
        var parts = standIn.Parts;
        var totalTags = family
            .Where(r => r.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(r => r.Tag)
            .ToList();
        var debtTags = parts
            .IfrsTags.Concat(parts.RefusingIfrsTags)
            .Concat(totalTags)
            .Distinct()
            .ToList();
        var readTags = debtTags
            .Concat(parts.CalculationParentIfrsTags)
            .Concat(parts.CeilingIfrsTags)
            .Concat(parts.ZeroRefusingIfrsTags)
            .Distinct()
            .ToList();
        var ifrsConcepts = await financialConceptRepository.Resolve(
            [FactTaxonomy.IfrsFull],
            readTags,
            cancellationToken
        );
        var parentIds = ifrsConcepts
            .Where(c => parts.CalculationParentIfrsTags.Contains(c.Tag))
            .Select(c => c.Id)
            .ToList();
        var arcs = await financialConceptCalculationRepository
            .GetByIssuerIds(issuerIds)
            .Where(c => parentIds.Contains(c.ParentConceptId))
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
            .Select(c => new ConceptKey(c.Id, c.Taxonomy, c.Tag))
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
        var ifrsConcepts = await financialConceptRepository.Resolve(
            [FactTaxonomy.IfrsFull],
            ifrsTags,
            cancellationToken
        );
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
    /// True when <see cref="Load"/> can give <paramref name="standIn"/> any figure: a presented line or a
    /// reclassification date needs only the facts and statements, an anchored or summing definition needs the anchor
    /// repository, and one that reads none of them needs a host source.
    /// </summary>
    public static bool CanLoad(
        AnchoredStandIn standIn,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IEnumerable<IStandInFactSource> sources
    ) =>
        standIn.ReadsPresented
        || standIn.DropsFigures
        || (
            standIn.ReadsAnchors || standIn.ReadsParts
                ? financialConceptAnchorRepository != null
                : sources?.Any() == true
        );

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
        if (
            history.StandIns.Count == 0
            && history.CombinedConceptIds.Count == 0
            && history.DroppedFacts.Count == 0
        )
            return [.. statementFacts];
        FinancialConceptAliases.TryResolve(standIn.Alias, out var family);
        var pairs = family.Select(r => (r.Taxonomy, r.Tag)).ToHashSet();
        var concepts = (
            await financialConceptRepository.Resolve(
                family.Select(r => r.Taxonomy).Distinct().ToList(),
                family.Select(r => r.Tag).Distinct().ToList(),
                cancellationToken
            )
        )
            .Where(c => pairs.Contains((c.Taxonomy, c.Tag)))
            .ToList();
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
        return
        [
            .. standIn
                .ForStatement(
                    statementFacts,
                    fiscalYear,
                    folded,
                    history.CombinedConceptIds,
                    balanceSheetDate,
                    history.DroppedFacts,
                    priority.Keys.ToHashSet()
                )
                .Select(history.InItsPlace),
        ];
    }
}
