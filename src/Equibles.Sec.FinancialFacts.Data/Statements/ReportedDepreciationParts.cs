using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The depreciation and amortization an IFRS company states only in parts: its own cash-flow add-back lines, each
/// anchored under the IFRS depreciation and amortisation add-back (Schneider FY2025: 871M of property, plant and
/// equipment plus 781M of intangible assets) or under the one that includes impairment (Legrand FY2025: four lines,
/// 409.1M). A report proves only that each line is part of the IFRS concept, never that the lines are all of it, so a
/// sum stands only where nothing in the report says otherwise, and a doubtful period stays empty: see
/// <see cref="Sums"/>. <see cref="DepreciationTotal"/> reads the sums in the fiscal years nothing else states.
/// </summary>
public static class ReportedDepreciationParts
{
    public const string WithImpairmentTag =
        "AdjustmentsForDepreciationAndAmortisationExpenseAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss";

    public const string PlainTag = "AdjustmentsForDepreciationAndAmortisationExpense";

    /// <summary>The IFRS add-backs a part is anchored under, and a line that bundles them is anchored over.</summary>
    public static IReadOnlyList<string> TreeTags { get; } =
    [
        WithImpairmentTag,
        PlainTag,
        "AdjustmentsForDepreciationExpense",
        "AdjustmentsForAmortisationExpense",
        "AdjustmentsForAmortizationExpense",
    ];

    private static readonly Dictionary<string, string> ParentOf = new(StringComparer.Ordinal)
    {
        [PlainTag] = WithImpairmentTag,
        ["AdjustmentsForDepreciationExpense"] = PlainTag,
        ["AdjustmentsForAmortisationExpense"] = PlainTag,
        ["AdjustmentsForAmortizationExpense"] = PlainTag,
    };

    private static readonly HashSet<string> PlainTree = [.. TreeTags.Skip(1)];

    /// <summary>The IFRS impairment add-backs, the branch beside depreciation and amortisation, share this prefix.</summary>
    public const string ImpairmentTagPrefix = "AdjustmentsForImpairmentLoss";

    public static bool IsImpairmentTag(string tag) =>
        tag?.StartsWith(ImpairmentTagPrefix, StringComparison.Ordinal) == true;

    // The impairment add-backs of receivables, inventories and financial assets: none is impairment of the assets
    // depreciation writes down.
    private static readonly string[] OtherImpairmentTagEndings =
    [
        "Inventories",
        "TradeAndOtherReceivables",
        "LoansAndAdvances",
        "FinancialAssets",
    ];

    /// <summary>
    /// True for an impairment add-back of the assets depreciation writes down, or of assets it does not name. The
    /// general one stays in, so impairment of receivables tagged on it still counts (Piaggio FY2025: 1.898M beside its
    /// 1.913M receivables impairment).
    /// </summary>
    public static bool IsAssetImpairmentTag(string tag) =>
        IsImpairmentTag(tag)
        && !OtherImpairmentTagEndings.Any(ending => tag.EndsWith(ending, StringComparison.Ordinal));

    // A line named for provisions, financing costs, a discontinued operation or an "of which" share is not asset
    // depreciation, or repeats another line: BICO FY2025 tags its total "including discontinued operations" beside the
    // discontinued part, Vetoquinol "depreciation and provisions", Barratt "amortisation of facility fees". Names come
    // in the filer's language, so the common ones are listed.
    private static readonly Regex NotDepreciation = new(
        "provision|accantonament|avs[aä]ttning|avsetning|r[uü]ckstellung|voorziening|borrowing|facility ?fee"
            + "|subordinated|issue ?cost|disc(ontinued)? ?op|avvecklad|varav|of ?which",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // A line named for impairment includes it whatever its anchor says (Kesko: "depreciation and impairment for
    // right-of-use assets" anchored under the plain add-back). French "dépréciation" is impairment, so it counts
    // accented or beside a French word, never as the English "depreciation" (Schneider's lines).
    private static readonly Regex NamesImpairment = new(
        "impair|writedown|writtendown|svalutazion|perdit[ae]divalore|nedskriv|wertminderung|au(ss|ß)erplanm"
            + "|deterioro|waardevermindering|imparidade|dépr[eé]ciation|depréciation"
            + "|^(?=.*(amortissement|dotation|immobilisation)).*depreciation|pertesdevaleur|utrat[ay]warto"
            + "|odpis\\w{0,2}aktualizuj|arvonalentum|arvonalennu|znehodnocen",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // A line under the impairment branch named for receivables, inventories, financial assets or investments states
    // no impairment of the assets depreciation writes down (Playtech: "impairment of other receivables"; Vidrala:
    // "deterioro de valor de existencias"; Schneider: "investments in associates and joint ventures").
    private static readonly Regex NamesOtherImpairment = new(
        "(?<!otherthantradeandother)receivabl|baddebt|doubtful|debtor|deudor|expectedcredit|creditloss|ifrs9"
            + "|vatrecover|cr[eé]ances|crediti(?!nstitut)|forderung|fordring|vordering|nale[zż]no|saamis|recebíve"
            + "|inventor|existencias|rimanenze|magazzin|vorr[aä]te|varulager|varelager|obsolet"
            + "|(?<!share|equity|rolling)stocks?(?!holder|option|based|award|exchange|market)"
            + "|(?<!non|otherthan)financialasset|financialfixedasset|financialinstrument|instrumentosfinancieros"
            + "|strumentifinanziari|instrumentsfinanciers|actifsfinanciers|activosfinancieros|ativosfinanceiros"
            + "|contractasset|(?<!non)currentasset|(?<!no)circulante|securities|loan"
            + "|(?<!otherthan)investment(?!propert)|associate|jointventure|equityaccounted|equitymethod|subsidiar",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    /// <summary>
    /// One company line as one report anchors it: the IFRS concepts it is <paramref name="Under"/> (a part of) and
    /// <paramref name="Over"/> (wider than). <paramref name="Name"/> is its tag and label.
    /// </summary>
    public sealed record Line(
        Guid DocumentId,
        Guid ConceptId,
        string Name,
        IReadOnlySet<string> Under,
        IReadOnlySet<string> Over
    );

    /// <summary>
    /// One sum per exact period and unit, from the newest report that states the period in any fact given: a report
    /// that restates the period decides it, so when it gives no sum the period has none. A period a report dates below a
    /// later one of its length, with none of that length a year after it, is misdated and states nothing. A report's
    /// lines anchored under the add-backs are the parts, and the sum stands only when:
    /// <list type="bullet">
    /// <item>no line of the report is anchored over an add-back without being a part (Safran FY2025 bundles
    /// provisions with depreciation in one line), and no part is anchored over a concept another part sits under;</item>
    /// <item>at least two parts state a charge, none is negative, and no two state the same amount;</item>
    /// <item>the report states no figure of the alias or of the IFRS lines that include impairment
    /// (<paramref name="statingFacts"/>), and no part is named for something other than depreciation;</item>
    /// <item>no newer report restates a year the report states with other parts and another total: the company changed
    /// what it adds back, so the years only the older report states are on a basis it left (Zalaris's FY2024 report
    /// adds back 49.6M of contract-cost amortisation for FY2024, its FY2025 report restates FY2024 without it, so
    /// FY2023 has no sum).</item>
    /// </list>
    /// A sum is plain depreciation and amortization only when every part is anchored under the plain add-back, none is
    /// named for impairment, and the report states impairment of the assets depreciation writes down on a line of its
    /// own (<paramref name="impairmentFacts"/>, or a line under the impairment branch not named for receivables,
    /// inventories, financial assets or investments): otherwise impairment may sit inside a part (Worldline FY2025
    /// anchors its 4,937M "impairment of long-term assets / amortisation of customer relationships" under the plain
    /// add-back), so the sum includes impairment, and then stands only when no such impairment is stated beside it.
    /// </summary>
    public static List<FinancialFact> Sums(
        IReadOnlyCollection<Line> lines,
        IReadOnlyCollection<FinancialFact> lineFacts,
        IReadOnlyCollection<FinancialFact> statingFacts,
        IReadOnlyCollection<FinancialFact> impairmentFacts
    )
    {
        var linesByDocument = lines.ToLookup(line => line.DocumentId);
        var misdated = MisdatedPeriods([.. lineFacts, .. statingFacts, .. impairmentFacts]);
        bool Dated(FinancialFact fact) =>
            IsConsolidatedDuration(fact) && !misdated.Contains(Key(fact));
        var stating = statingFacts.Where(Dated).Select(Key).ToHashSet();
        var impairments = impairmentFacts.Where(Dated).ToLookup(Key, f => f.Value);
        var lineFactsByReport = lineFacts.Where(Dated).ToLookup(Key);
        var periodsByReport = lineFactsByReport.Select(g => g.Key).ToLookup(key => key.DocumentId);
        var deciding = lineFacts
            .Concat(statingFacts)
            .Concat(impairmentFacts)
            .Where(f => f.DocumentId != null && Dated(f))
            .GroupBy(f => (f.EquityIssuerId, f.PeriodStart, f.PeriodEnd, f.Unit))
            .ToDictionary(
                period => period.Key,
                period =>
                    Key(
                        period
                            .OrderByDescending(f => f.FiledDate)
                            .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
                            .First()
                    )
            );

        Dictionary<Guid, FinancialFact> FactsOf(ReportPeriod key) =>
            lineFactsByReport[key]
                .GroupBy(f => f.FinancialConceptId)
                .ToDictionary(g => g.Key, Latest);

        Dictionary<Guid, decimal> ChargesOf(ReportPeriod key)
        {
            var reportLines = linesByDocument[key.DocumentId].ToList();
            return FactsOf(key)
                .Where(fact => fact.Value.Value != 0m)
                .Where(fact => reportLines.Any(line => line.ConceptId == fact.Key && IsPart(line)))
                .ToDictionary(fact => fact.Key, fact => fact.Value.Value);
        }

        bool RestatedWithOtherParts(ReportPeriod key, Guid issuerId) =>
            periodsByReport[key.DocumentId]
                .Where(period => period.Unit == key.Unit)
                .Any(period =>
                {
                    var newest = deciding[(issuerId, period.Start, period.End, period.Unit)];
                    if (newest.DocumentId == key.DocumentId)
                        return false;
                    var theirs = ChargesOf(newest);
                    var ours = ChargesOf(period);
                    return theirs.Count > 0
                        && !theirs.Keys.ToHashSet().SetEquals(ours.Keys)
                        && theirs.Values.Sum() != ours.Values.Sum();
                });

        return deciding
            .Select(period =>
            {
                var key = period.Value;
                if (RestatedWithOtherParts(key, period.Key.EquityIssuerId))
                    return null;
                return Sum(
                    linesByDocument[key.DocumentId].ToDictionary(line => line.ConceptId),
                    FactsOf(key),
                    stating.Contains(key),
                    impairments[key].ToList()
                );
            })
            .OfType<FinancialFact>()
            .ToList();
    }

    private static bool IsPart(Line line) =>
        line.Under.Any(tag => PlainTree.Contains(tag) || tag == WithImpairmentTag);

    private static FinancialFact Latest(IEnumerable<FinancialFact> facts) =>
        facts.OrderByDescending(f => f.FiledDate).First();

    private static FinancialFact Sum(
        Dictionary<Guid, Line> reportLines,
        Dictionary<Guid, FinancialFact> facts,
        bool reportStatesTheCharge,
        List<decimal> impairmentValues
    )
    {
        Line LineOf(Guid conceptId) => reportLines.GetValueOrDefault(conceptId);
        bool IsUnder(Guid conceptId, Func<string, bool> tag) =>
            LineOf(conceptId)?.Under.Any(tag) == true;

        var plain = facts.Keys.Where(id => IsUnder(id, PlainTree.Contains)).ToList();
        var mixed = facts
            .Keys.Where(id => IsUnder(id, WithImpairmentTag.Equals))
            .Where(id => !IsUnder(id, PlainTree.Contains))
            .ToList();
        if (plain.Count == 0 && mixed.Count == 0)
            return null;
        var parts = plain.Concat(mixed).ToHashSet();
        if (reportStatesTheCharge || Overlaps(reportLines.Values, parts, LineOf))
            return null;

        var values = parts.Select(id => facts[id].Value).ToList();
        var charges = values.Where(v => v != 0m).ToList();
        if (charges.Count < 2 || values.Any(v => v < 0m))
            return null;
        if (charges.Distinct().Count() < charges.Count)
            return null;
        if (parts.Any(id => NotDepreciation.IsMatch(LineOf(id).Name ?? "")))
            return null;

        var separateImpairment = facts
            .Keys.Where(id => !parts.Contains(id) && StatesAssetImpairment(LineOf(id)))
            .Select(id => facts[id].Value)
            .Concat(impairmentValues)
            .ToList();
        var withImpairment =
            mixed.Count > 0
            || parts.Any(id => NamesImpairment.IsMatch(ConceptNames.Squeezed(LineOf(id).Name)))
            || separateImpairment.Count == 0;
        if (withImpairment && separateImpairment.Any(v => v != 0m))
            return null;

        var stating = Latest(parts.Select(id => facts[id]));
        var sum = stating.Restamped(stating.FiscalYear, stating.FiscalPeriod);
        sum.FinancialConceptId = withImpairment
            ? DepreciationTotal.ImpairmentInclusiveSumConceptId
            : DepreciationTotal.ConceptId;
        sum.Value = values.Sum();
        return sum;
    }

    private static bool StatesAssetImpairment(Line line) =>
        line?.Under.Any(IsAssetImpairmentTag) == true
        && !NamesOtherImpairment.IsMatch(ConceptNames.Squeezed(line.Name));

    // True when a line of the report bundles the charge without being a part, or a part is wider than a concept
    // another part sits under: either way the parts miss or repeat some of the charge.
    private static bool Overlaps(
        IEnumerable<Line> reportLines,
        IReadOnlySet<Guid> parts,
        Func<Guid, Line> lineOf
    )
    {
        foreach (var line in reportLines)
        {
            var wider = line.Over.Where(TreeTags.Contains).ToList();
            if (wider.Count == 0)
                continue;
            if (!parts.Contains(line.ConceptId))
                return true;
            var others = parts.Where(other => other != line.ConceptId).Select(lineOf);
            if (others.Any(other => other.Under.Any(tag => wider.Any(w => IsWithin(tag, w)))))
                return true;
        }
        return false;
    }

    // True when tag is ancestor or sits below it in the add-back tree.
    private static bool IsWithin(string tag, string ancestor)
    {
        for (var current = tag; current != null; current = ParentOf.GetValueOrDefault(current))
        {
            if (current == ancestor)
                return true;
        }
        return false;
    }

    // A report's period below a later one of its length, with none of its length a year after it, is misdated, so its
    // figures neither decide nor sum it: Oxford Instruments' FY2024 report dates comparatives 2021-22 that hold 2022-23.
    private static HashSet<ReportPeriod> MisdatedPeriods(IEnumerable<FinancialFact> facts)
    {
        var periods = facts.Where(IsConsolidatedDuration).Select(Key).ToHashSet();
        var byReport = periods.ToLookup(period => period.DocumentId);
        return periods
            .Where(period =>
            {
                var later = byReport[period.DocumentId]
                    .Where(other => other.End > period.End && SameLength(other, period))
                    .ToList();
                return later.Count > 0 && !later.Any(other => YearApart(period, other));
            })
            .ToHashSet();
    }

    // Quarters, halves and 52- or 53-week years of one length differ by a few days.
    private static bool SameLength(ReportPeriod one, ReportPeriod other) =>
        Math.Abs(Length(one) - Length(other)) <= 10;

    private static bool YearApart(ReportPeriod earlier, ReportPeriod later)
    {
        var days = later.End.DayNumber - earlier.End.DayNumber;
        return days >= FiscalPeriodSpanDays.MinAnnual && days <= FiscalPeriodSpanDays.MaxAnnual;
    }

    private static int Length(ReportPeriod period) => period.End.DayNumber - period.Start.DayNumber;

    private static ReportPeriod Key(FinancialFact fact) =>
        new(fact.DocumentId ?? Guid.Empty, fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    private readonly record struct ReportPeriod(
        Guid DocumentId,
        DateOnly Start,
        DateOnly End,
        string Unit
    );

    private static bool IsConsolidatedDuration(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Duration
        && fact.DimensionsKey == ""
        && Span(fact) is > 0 and <= FiscalPeriodSpanDays.MaxAnnual;

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
}
