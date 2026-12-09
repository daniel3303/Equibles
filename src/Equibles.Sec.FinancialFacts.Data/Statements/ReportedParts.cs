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

    /// <summary>True when a company line's tag and label name borrowed money.</summary>
    public static bool IsDebtName(string name) =>
        name != null && NamesDebt.IsMatch(ConceptNames.Squeezed(name));

    /// <summary>
    /// One company line as one report anchors it: the IFRS concepts it is <paramref name="Under"/> (a part of) and
    /// <paramref name="Over"/> (wider than). <paramref name="Name"/> is its tag and label.
    /// </summary>
    public sealed record AnchoredLine(
        Guid DocumentId,
        string Name,
        IReadOnlySet<string> Under,
        IReadOnlySet<string> Over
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
        var sum = stating.Restamped(stating.FiscalYear, stating.FiscalPeriod);
        sum.FinancialConceptId = conceptId;
        sum.Value = total;
        return sum;
    }

    private static (Guid? DocumentId, DateOnly End, string Unit) Key(FinancialFact fact) =>
        (fact.DocumentId, fact.PeriodEnd, fact.Unit);

    private static bool IsConsolidated(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Instant && fact.DimensionsKey == "";
}
