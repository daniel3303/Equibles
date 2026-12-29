using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The standard IFRS lines a company states a balance in by type when it states no total, such as current bonds and
/// current bank loans for short-term debt (Wolters Kluwer, 31 December 2025: 500M of bonds and 221M of other
/// borrowings, 721M). <see cref="AnchoredStandIn.Parts"/> sums them; see <see cref="Sums"/> for when a sum stands.
/// </summary>
/// <param name="IfrsTags">The IFRS lines that each state one type of the balance.</param>
/// <param name="Nested">Pairs of lines where the second is a kind of the first, so the two never both count.</param>
/// <param name="CeilingIfrsTags">The IFRS totals the sum can never exceed.</param>
/// <param name="RefusingIfrsTags">IFRS lines of the same balance outside the types: one stated beside them means the
/// types are not all of it.</param>
/// <param name="WiderLiabilityTags">The wider IFRS liabilities a company line can sit under without being one of the
/// types: a line among them named for debt holds a balance the sum would miss (Elecnor, 31 December 2025: 81.8M of
/// issued securities under current liabilities beside 30.8M of loans).</param>
/// <param name="ZeroRefusingIfrsTags">IFRS lines that can hold borrowings outside the types: a sum of zero stands only
/// where the report states none of them with a balance, so zero type lines never read as no debt beside them.</param>
public sealed record ReportedParts(
    IReadOnlyList<string> IfrsTags,
    IReadOnlyList<(string Whole, string Part)> Nested,
    IReadOnlyList<string> CeilingIfrsTags,
    IReadOnlyList<string> RefusingIfrsTags,
    IReadOnlyList<string> WiderLiabilityTags,
    IReadOnlyList<string> ZeroRefusingIfrsTags
)
{
    /// <summary>
    /// The wider IFRS liabilities whose calculation block can prove a balance (<see cref="CalculatedSums"/>): current
    /// liabilities, which the borrowings and the other lines of a balance sheet add up to. Empty for a balance the route
    /// does not read.
    /// </summary>
    public IReadOnlyList<string> CalculationParentIfrsTags { get; init; } = [];

    /// <summary>
    /// The IFRS bank overdrafts a company classifies inside cash and cash equivalents. The calculation route never counts
    /// such a line as debt on its own, as the company's own borrowings leave it out (Kier, 30 June 2025: short-term
    /// borrowings of 0 beside 1,221.4M of notional-pool overdrafts; Johnson Matthey, 31 March 2023: 155M of borrowings
    /// beside 13M of overdrafts). A company debt line anchored over one beside a borrowing keeps it, since that line is
    /// the company's own debt figure (Elior, 30 September 2025: one line of short-term financial debt over its
    /// overdrafts and current borrowings, 478M), and a company line anchored under one is an overdraft, not a borrowing
    /// the parts leave out.
    /// </summary>
    public IReadOnlyList<string> CashOverdraftIfrsTags { get; init; } = [];

    /// <summary>The IFRS lease liabilities, which a debt line the calculation route sums must leave out.</summary>
    public static IReadOnlyList<string> LeaseLiabilityTags { get; } =
    ["CurrentLeaseLiabilities", "LeaseLiabilities", "NoncurrentLeaseLiabilities"];

    /// <summary>The IFRS totals of current liabilities whose calculation blocks the debt route reads.</summary>
    public static IReadOnlyList<string> CurrentCalculationParentTags { get; } =
    [
        "CurrentLiabilities",
        "CurrentLiabilitiesOtherThanLiabilitiesIncludedInDisposalGroupsClassifiedAsHeldForSale",
        "CurrentFinancialLiabilities",
    ];

    /// <summary>The wider IFRS liabilities of a current balance (<see cref="WiderLiabilityTags"/>).</summary>
    public static IReadOnlyList<string> CurrentWiderLiabilityTags { get; } =
    [
        "CurrentLiabilities",
        "CurrentLiabilitiesOtherThanLiabilitiesIncludedInDisposalGroupsClassifiedAsHeldForSale",
        "CurrentFinancialLiabilities",
        "OtherCurrentFinancialLiabilities",
        "OtherCurrentLiabilities",
        "FinancialLiabilities",
        "Liabilities",
    ];

    /// <summary>The wider IFRS liabilities of a non-current balance (<see cref="WiderLiabilityTags"/>).</summary>
    public static IReadOnlyList<string> NoncurrentWiderLiabilityTags { get; } =
    [
        "NoncurrentLiabilities",
        "NoncurrentFinancialLiabilities",
        "OtherNoncurrentFinancialLiabilities",
        "OtherNoncurrentLiabilities",
        "FinancialLiabilities",
        "Liabilities",
    ];

    // A company line named for borrowed money. Names come in the filer's language and tags run words together, so
    // the common words are listed and matched without spaces; a name the list misses lets a partial sum through.
    private static readonly Regex NamesDebt = new(
        "borrow|loan|bond|bonos|debenture|commercialpaper|overdraft|(?<!non|ej|icke|ikke)interestbearing|debt"
            + "|mortgage|facilit|funding|financing|securiti[sz]ation|(?<!credit)notes(?!to)|promissory|bank(?!guarant)"
            + "|creditinstitut|lineofcredit|revolv|pr[eé]stamo|empr[eé]stimo|prestit|emprunt|lening|lån|laan|laina"
            + "|darlehen|anleihe|schuldschein|kredit(?!or)|krediet|kredyt|po[zż]yczk|obligacion|obriga[cç]|obbligazion"
            + "|obligatai|obligasjon|valoresnegociables|pagar[eé]|billetsdetr|cr[eé]dito|[eé]tablissementsdecr"
            + "|d[ií]vida|deudasfinanc|deudafinanc|dettesfinanc|dettefinanc|endettement|debitifinanz|debitiversobanch"
            + "|finanzschuld|financiamento|financiamiento|finanziament|financement|finanzierung"
            + "|(?<!ej|icke)r[aä]nteb[aä]rande|(?<!ikke)renteb(æ|ae)rende|(?<!un)verzinslich|korollis",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // A company line named for leases, unless a word that leaves them out comes first ("excluding obligations related
    // to lease agreements"); the calculation route never counts it as debt, whatever its anchors.
    private static readonly Regex NamesLease = new(
        "(?<!(excluding|exclusive|exkl|hors|ohne|otherthan|senza|utan|uden|zonder).*)"
            + "(?<!re)leas(e|ing)|(?<!al)locati|arrendamient|arrendament|locazion|rightofuse|nyttjander",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    /// <summary>True when a company line's tag and label name borrowed money.</summary>
    public static bool IsDebtName(string name) =>
        name != null && NamesDebt.IsMatch(ConceptNames.Squeezed(name));

    /// <summary>
    /// True when a line's label names leases of any kind: not one that leaves them out, nor one that names finance or
    /// capital leases alone, which says the operating leases stand elsewhere.
    /// </summary>
    public static bool NamesLeasesOfAnyKind(string name) =>
        name != null
        && ConceptNames.Squeezed(name) is var squeezed
        && NamesLease.IsMatch(squeezed)
        && !NamesOnlyFinanceLeases.IsMatch(squeezed);

    private static readonly Regex NamesOnlyFinanceLeases = new(
        "^(?!.*operating).*(financ(e|ing)|capital(ized)?)leas",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    /// <summary>
    /// One company line as one report anchors it: the IFRS concepts it is <paramref name="Under"/> (a part of) and
    /// <paramref name="Over"/> (wider than). <paramref name="Name"/> is its tag and label.
    /// </summary>
    public sealed record AnchoredLine(
        Guid DocumentId,
        string Name,
        IReadOnlySet<string> Under,
        IReadOnlySet<string> Over,
        Guid ConceptId = default
    );

    /// <summary>
    /// One sum per balance date and unit, from the newest report that states a type or a refusing line at that date:
    /// a report that restates the date decides it, so when it gives no sum the date has none, and a report stored twice
    /// decides through its copy that stores anchors (<see cref="DecidingReport"/>). A report's lines are a complete
    /// breakdown only when:
    /// <list type="bullet">
    /// <item>the report stores its anchors (<paramref name="anchoredDocuments"/>): without them nothing shows whether
    /// a company line holds more of the balance, so a report filed without anchors, such as any SEC filing, sums
    /// nothing;</item>
    /// <item>none of its company lines (<paramref name="lines"/>) is anchored to a type or to the alias's own lines
    /// (<paramref name="totalTags"/>), and none named for debt sits under a wider liability
    /// (<see cref="WiderLiabilityTags"/>);</item>
    /// <item>it states no line of <see cref="RefusingIfrsTags"/> at that date;</item>
    /// <item>no type it states is negative, no type is a kind of another it also states, and the sum fits within every
    /// ceiling the report states. One type is enough: with the anchors, nothing else in the report holds the balance,
    /// as H&amp;M's 30 November 2025 loans of 2,345M current and 18,330M non-current show. A sum of zero stands too
    /// (H&amp;M, 30 November 2024: no current loans beside 14,117M of non-current ones), unless the report states a
    /// balance on a line of <see cref="ZeroRefusingIfrsTags"/>.</item>
    /// </list>
    /// <paramref name="tagById"/> names the IFRS line of each fact in <paramref name="facts"/>; a fact of no type, no
    /// ceiling and no refusing line is ignored, and each sum carries <paramref name="conceptId"/>.
    /// </summary>
    public List<FinancialFact> Sums(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<Guid, string> tagById,
        IReadOnlySet<Guid> anchoredDocuments,
        IReadOnlyCollection<AnchoredLine> lines,
        IReadOnlyCollection<string> totalTags,
        Guid conceptId
    )
    {
        string TagOf(FinancialFact fact) => tagById.GetValueOrDefault(fact.FinancialConceptId);
        var refusedDocuments = lines
            .Where(line => Refuses(line, totalTags))
            .Select(line => line.DocumentId)
            .ToHashSet();
        var consolidated = facts.Where(f => f.DocumentId != null && IsConsolidated(f)).ToList();
        var figures = DecidingReport.FiguresOf(consolidated);
        var ceilings = consolidated
            .Where(f => CeilingIfrsTags.Contains(TagOf(f)))
            .ToLookup(Key, f => f.Value);
        var refusingBalances = consolidated
            .Where(f => RefusingIfrsTags.Contains(TagOf(f)) && f.Value != 0m)
            .Select(Key)
            .ToHashSet();
        var zeroRefusingBalances = consolidated
            .Where(f => ZeroRefusingIfrsTags.Contains(TagOf(f)) && f.Value != 0m)
            .Select(Key)
            .ToHashSet();
        return consolidated
            .Where(f => IfrsTags.Contains(TagOf(f)) || RefusingIfrsTags.Contains(TagOf(f)))
            .GroupBy(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit))
            .Select(date =>
            {
                var newest = DecidingReport.Of(date, anchoredDocuments.Contains, figures);
                var report = newest.DocumentId.Value;
                var key = Key(newest);
                if (
                    !anchoredDocuments.Contains(report)
                    || refusedDocuments.Contains(report)
                    || refusingBalances.Contains(key)
                )
                    return null;
                var types = date.Where(f => f.DocumentId == report && IfrsTags.Contains(TagOf(f)));
                var sum = Sum(types.ToList(), tagById, ceilings[key].ToList(), conceptId);
                return sum is { Value: 0m } && zeroRefusingBalances.Contains(key) ? null : sum;
            })
            .OfType<FinancialFact>()
            .ToList();
    }

    /// <summary>
    /// One sum per balance date and unit that a report's calculation blocks prove, for the dates <see cref="Sums"/>
    /// leaves empty. The deciding report is chosen as there, and it must store anchors and arcs. Over each block of it
    /// whose parent is one of <see cref="CalculationParentIfrsTags"/>, the debt parts are the IFRS lines of debt and the
    /// company lines anchored to them (Elior, 30 September 2025: one line of 478M beside 53M of leases, all of current
    /// liabilities), never an overdraft the company classifies inside cash (<see cref="CashOverdraftIfrsTags"/>: Kier's
    /// 1,402M at 30 June 2026 is no debt). A block that does not tie out is ignored. Otherwise the date has no sum when a part is anchored to
    /// a lease liability, named for leases or over anything wider than debt (BIC, 31 December 2025: current borrowings
    /// and financial debts, over the current lease liabilities), when another line of the block, or a line under a
    /// wider liability (<see cref="WiderLiabilityTags"/>), is named for debt and states a balance (Teleperformance:
    /// "other current financial liabilities including debts"), when a part or its weight is
    /// negative, when the report states debt the block leaves out, when the sum is zero beside a balance on a line of
    /// <see cref="ZeroRefusingIfrsTags"/>, when it exceeds a ceiling the report states, or when two blocks differ.
    /// </summary>
    /// <param name="facts">The consolidated instant facts of the blocks' concepts, the debt lines, the ceilings and the
    /// company lines of <paramref name="lines"/>.</param>
    /// <param name="tagById">The tag of every IFRS concept in <paramref name="facts"/> and in the blocks.</param>
    /// <param name="blocks">The calculation blocks of the reports that hold one.</param>
    /// <param name="lines">The company lines of the blocks, those anchored to debt and those under a wider liability, as
    /// each report anchors them; <see cref="AnchoredLine.ConceptId"/> names the concept.</param>
    public List<FinancialFact> CalculatedSums(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<Guid, string> tagById,
        IReadOnlySet<Guid> anchoredDocuments,
        IReadOnlyCollection<CalculationBlock> blocks,
        IReadOnlyCollection<AnchoredLine> lines,
        IReadOnlyCollection<string> totalTags,
        Guid conceptId
    )
    {
        if (CalculationParentIfrsTags.Count == 0)
            return [];
        var debtTags = IfrsTags
            .Concat(RefusingIfrsTags)
            .Concat(totalTags)
            .ToHashSet(StringComparer.Ordinal);
        var lineByConcept = lines
            .Where(line => line.ConceptId != default)
            .GroupBy(line => (line.DocumentId, line.ConceptId))
            .ToDictionary(g => g.Key, g => g.First());
        var arcDocuments = blocks.Select(block => block.DocumentId).ToHashSet();
        var consolidated = facts.Where(f => f.DocumentId != null && IsConsolidated(f)).ToList();

        string TagOf(Guid id) => tagById.GetValueOrDefault(id);
        AnchoredLine LineOf(Guid documentId, Guid id) =>
            TagOf(id) != null ? null : lineByConcept.GetValueOrDefault((documentId, id));
        bool IsDebt(Guid documentId, Guid id) =>
            TagOf(id) is { } tag
                ? debtTags.Contains(tag)
                : LineOf(documentId, id) is { } line
                    && line.Under.Concat(line.Over).Any(debtTags.Contains);

        // Current liabilities count as stating the date too: a newer report that restates the balance sheet without
        // arcs decides the date, so no older report's arcs speak for it.
        var stating = consolidated
            .Where(f =>
                (f.DocumentId is { } document && IsDebt(document, f.FinancialConceptId))
                || CeilingIfrsTags.Contains(TagOf(f.FinancialConceptId))
                || CalculationParentIfrsTags.Contains(TagOf(f.FinancialConceptId))
            )
            .ToList();
        var figures = DecidingReport.FiguresOf(consolidated);
        return stating
            .GroupBy(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit))
            .Select(date =>
            {
                var newest = DecidingReport.Of(
                    date,
                    document =>
                        anchoredDocuments.Contains(document) && arcDocuments.Contains(document),
                    figures
                );
                if (
                    newest.DocumentId is not { } report
                    || !anchoredDocuments.Contains(report)
                    || !arcDocuments.Contains(report)
                )
                    return null;
                var key = Key(newest);
                var atDate = consolidated.Where(f => Key(f) == key).ToList();
                // A line named for debt under a wider liability, in a block or not, holds borrowings no part shows.
                if (
                    atDate.Any(f =>
                        f.Value != 0m
                        && !IsDebt(report, f.FinancialConceptId)
                        && LineOf(report, f.FinancialConceptId) is { } line
                        && line.Under.Any(WiderLiabilityTags.Contains)
                        && IsDebtName(line.Name)
                        && !IsCashOverdraft(line)
                    )
                )
                    return null;
                return SumOfBlocks(
                    atDate,
                    blocks.Where(block => block.DocumentId == report).ToList(),
                    TagOf,
                    id => LineOf(report, id),
                    id => IsDebt(report, id),
                    debtTags,
                    conceptId
                );
            })
            .OfType<FinancialFact>()
            .ToList();
    }

    private FinancialFact SumOfBlocks(
        List<FinancialFact> atDate,
        List<CalculationBlock> blocks,
        Func<Guid, string> tagOf,
        Func<Guid, AnchoredLine> lineOf,
        Func<Guid, bool> isDebt,
        IReadOnlySet<string> debtTags,
        Guid conceptId
    )
    {
        var values = atDate
            .GroupBy(f => f.FinancialConceptId)
            .ToDictionary(g => g.Key, g => g.Select(f => f.Value).ToList());
        var statedDebt = values
            .Where(pair => pair.Value.Any(v => v != 0m) && isDebt(pair.Key))
            .Select(pair => pair.Key)
            .ToHashSet();
        var ceilings = atDate
            .Where(f => CeilingIfrsTags.Contains(tagOf(f.FinancialConceptId)))
            .Select(f => f.Value)
            .ToList();
        var zeroRefusing = atDate.Any(f =>
            ZeroRefusingIfrsTags.Contains(tagOf(f.FinancialConceptId)) && f.Value != 0m
        );
        var sums = new List<(decimal Total, List<FinancialFact> Parts)>();
        var tied = blocks
            .Where(block => CalculationParentIfrsTags.Contains(tagOf(block.ParentConceptId)))
            .Select(block => block.Tie(id => values.TryGetValue(id, out var own) ? own : []))
            .Where(terms => terms != null);
        foreach (var terms in tied)
        {
            var parts = terms.Where(term => isDebt(term.ConceptId)).ToList();
            // A line named for debt that no anchor makes debt holds borrowings the parts leave out, even in a block
            // with no part of its own (Teleperformance: "other current financial liabilities including debts").
            if (
                terms.Any(term =>
                    !isDebt(term.ConceptId)
                    && lineOf(term.ConceptId) is { } line
                    && term.Value != 0m
                    && IsDebtName(line.Name)
                    && !IsCashOverdraft(line)
                )
            )
                return null;
            if (parts.Count == 0)
                continue;
            var partIds = parts.Select(part => part.ConceptId).ToHashSet();
            var companyParts = parts.Where(part => lineOf(part.ConceptId) != null).ToList();
            var total = parts.Sum(part => part.Value);
            var refused =
                companyParts.Any(part =>
                {
                    var line = lineOf(part.ConceptId);
                    return line.Under.Concat(line.Over).Any(LeaseLiabilityTags.Contains)
                        || NamesLease.IsMatch(ConceptNames.Squeezed(line.Name))
                        || line.Over.Any(tag =>
                            !debtTags.Contains(tag) && !CashOverdraftIfrsTags.Contains(tag)
                        );
                })
                || parts.Any(part => part.Value < 0m || part.Weight < 0m)
                || (total == 0m && zeroRefusing)
                || statedDebt.Any(id => !partIds.Contains(id))
                || ceilings.Any(ceiling => total > ceiling);
            if (refused)
                return null;
            sums.Add(
                (
                    total,
                    [
                        .. parts.Select(part =>
                            atDate
                                .Where(f => f.FinancialConceptId == part.ConceptId)
                                .MaxBy(f => f.FiledDate)
                        ),
                    ]
                )
            );
        }
        if (sums.Count == 0 || sums.Select(sum => sum.Total).Distinct().Count() > 1)
            return null;

        var stating = sums[0].Parts.OrderByDescending(f => f.FiledDate).First();
        var sum = stating.RestampedAsComputed(stating.FiscalYear, stating.FiscalPeriod);
        sum.FinancialConceptId = conceptId;
        sum.Value = sums[0].Total;
        return sum;
    }

    // A company line under an overdraft the company classifies inside cash is that overdraft (CashOverdraftIfrsTags).
    private bool IsCashOverdraft(AnchoredLine line) =>
        line.Under.Any(CashOverdraftIfrsTags.Contains);

    private bool Refuses(AnchoredLine line, IReadOnlyCollection<string> totalTags) =>
        line.Under.Concat(line.Over).Any(tag => IfrsTags.Contains(tag) || totalTags.Contains(tag))
        || (line.Under.Any(WiderLiabilityTags.Contains) && IsDebtName(line.Name));

    private FinancialFact Sum(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, string> tagById,
        List<decimal> ceilings,
        Guid conceptId
    )
    {
        var byTag = facts.GroupBy(f => tagById[f.FinancialConceptId]).ToList();
        // A line stated twice with different figures in one report leaves the balance unknown.
        if (byTag.Any(g => g.Select(f => f.Value).Distinct().Count() > 1))
            return null;
        var values = byTag.ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        if (
            values.Count == 0
            || values.Values.Any(v => v < 0m)
            || Nested.Any(pair => values.ContainsKey(pair.Whole) && values.ContainsKey(pair.Part))
        )
            return null;
        var total = values.Values.Sum();
        if (ceilings.Any(ceiling => total > ceiling))
            return null;

        var stating = facts.OrderByDescending(f => f.FiledDate).First();
        var sum = stating.RestampedAsComputed(stating.FiscalYear, stating.FiscalPeriod);
        sum.FinancialConceptId = conceptId;
        sum.Value = total;
        return sum;
    }

    private static (Guid? DocumentId, DateOnly End, string Unit) Key(FinancialFact fact) =>
        (fact.DocumentId, fact.PeriodEnd, fact.Unit);

    private static bool IsConsolidated(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Instant && fact.DimensionsKey == "";
}
