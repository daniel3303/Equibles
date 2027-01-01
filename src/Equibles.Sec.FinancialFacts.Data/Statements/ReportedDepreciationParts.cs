using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The depreciation and amortization an IFRS company states only in parts: its own cash-flow add-back lines, each
/// anchored under the IFRS depreciation and amortisation add-back (Zalaris FY2025: three lines, 70.28M) or under the
/// one that includes impairment (Legrand FY2025: four lines, 409.1M). A report proves only that each line is part of the IFRS concept, never that the lines are all of it, so a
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

    internal static readonly HashSet<string> PlainTree = [.. TreeTags.Skip(1)];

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

    // The IFRS depreciation and amortisation expense, none of which includes impairment: parts that add up to the
    // report's own lines of it exclude impairment (Zalaris FY2025: 33.18M + 4.356M + 32.744M).
    internal static readonly HashSet<string> ExpenseTags =
    [
        "DepreciationAndAmortisationExpense",
        "DepreciationExpense",
        "AmortisationExpense",
        "DepreciationPropertyPlantAndEquipment",
        "DepreciationRightofuseAssets",
        "DepreciationInvestmentProperty",
        "AmortisationIntangibleAssetsOtherThanGoodwill",
    ];

    // The IFRS impairment losses of the assets depreciation writes down, or of assets they do not name, recognised in
    // profit or loss.
    internal static readonly HashSet<string> StatedImpairmentTags =
    [
        "ImpairmentLoss",
        "ImpairmentLossRecognisedInProfitOrLoss",
        "ImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
        "ImpairmentLossRecognisedInProfitOrLossGoodwill",
        "ImpairmentLossRecognisedInProfitOrLossIntangibleAssetsAndGoodwill",
        "ImpairmentLossRecognisedInProfitOrLossIntangibleAssetsOtherThanGoodwill",
        "ImpairmentLossRecognisedInProfitOrLossPropertyPlantAndEquipment",
        "ImpairmentLossRecognisedInProfitOrLossPropertyPlantAndEquipmentIncludingRightofuseAssets",
        "ImpairmentLossRecognisedInProfitOrLossRightofuseAssets",
        "ImpairmentLossRecognisedInProfitOrLossInvestmentProperty",
    ];

    // A line under the expense that includes impairment states neither the expense nor the impairment apart.
    internal const string ExpenseWithImpairmentTag =
        "DepreciationAmortisationAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss";

    // The add-backs wider than depreciation and amortisation: a line under them named for it adds back some of the
    // charge outside the parts (Viridien: "depreciation and amortization capitalized in Earth Data surveys", -16.6M in
    // FY2024).
    internal static readonly HashSet<string> OtherAddBackTags =
    [
        "AdjustmentsForReconcileProfitLoss",
        "AdjustmentsToReconcileProfitLossOtherThanChangesInWorkingCapital",
        "OtherAdjustmentsForNoncashItems",
        "OtherAdjustmentsToReconcileProfitLoss",
    ];

    /// <summary>
    /// The IFRS concepts a report states beside its add-backs that bear on a sum: the expense and the impairment it
    /// states, which prove a sum plain, and the wider add-backs, under which a line may add back part of the charge
    /// (<see cref="Statement"/>).
    /// </summary>
    public static IReadOnlyList<string> StatementTags { get; } =
    [.. ExpenseTags, .. StatedImpairmentTags, ExpenseWithImpairmentTag, .. OtherAddBackTags];

    // A name for depreciation or amortisation, in the filer's language.
    internal static readonly Regex NamesCharge = new(
        "depreci|amorti|amortyz|avskriv|afskriv|afschrijv|ammortam|abschreib|poisto",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    /// <summary>
    /// True for a company line, anchored under <see cref="StatementTags"/>, that can bear on a sum: a line of the
    /// expense or the impairment, or a wider add-back named for depreciation or amortisation.
    /// </summary>
    public static bool BearsOnASum(Line line) =>
        line.Under.Any(tag => ExpenseTags.Contains(tag) || IncludesImpairment(tag))
        || AddsBackTheCharge(line);

    private static bool IncludesImpairment(string tag) =>
        StatedImpairmentTags.Contains(tag) || tag == ExpenseWithImpairmentTag;

    private static bool AddsBackTheCharge(Line line) =>
        line.Under.Any(OtherAddBackTags.Contains)
        && !line.Under.Any(tag => TreeTags.Contains(tag) || IsImpairmentTag(tag))
        && NamesCharge.IsMatch(line.Name ?? "")
        && !NotDepreciation.IsMatch(line.Name ?? "");

    // A line named for provisions, financing costs, a discontinued operation or an "of which" share is not asset
    // depreciation, or repeats another line: BICO FY2025 tags its total "including discontinued operations" beside the
    // discontinued part, Vetoquinol "depreciation and provisions", Barratt "amortisation of facility fees". Names come
    // in the filer's language, so the common ones are listed.
    internal static readonly Regex NotDepreciation = new(
        "provision|accantonament|avs[aä]ttning|avsetning|r[uü]ckstellung|voorziening|borrowing|facility ?fee"
            + "|subordinated|issue ?cost|disc(ontinued)? ?op|avvecklad|varav|of ?which",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // A line named for impairment includes it whatever its anchor says (Kesko: "depreciation and impairment for
    // right-of-use assets" anchored under the plain add-back). French "dépréciation" is impairment, so it counts
    // accented or beside a French word, never as the English "depreciation" (Schneider's lines).
    internal static readonly Regex NamesImpairment = new(
        "impair|writedown|writtendown|svalutazion|perdit[ae]divalore|nedskriv|wertminderung|au(ss|ß)erplanm"
            + "|deterioro|waardevermindering|imparidade|dépr[eé]ciation|depréciation"
            + "|^(?=.*(amortissement|dotation|immobilisation)).*depreciation|pertesdevaleur|utrat[ay]warto"
            + "|odpis\\w{0,2}aktualizuj|arvonalentum|arvonalennu|znehodnocen",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // A line under the impairment branch named for receivables, inventories, financial assets or investments states
    // no impairment of the assets depreciation writes down (Playtech: "impairment of other receivables"; Vidrala:
    // "deterioro de valor de existencias"; Schneider: "investments in associates and joint ventures").
    internal static readonly Regex NamesOtherImpairment = new(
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
    /// What the reports state beside their add-backs under <see cref="StatementTags"/>: the company
    /// <paramref name="Lines"/> that <see cref="BearsOnASum"/>, the IFRS concepts themselves by id
    /// (<paramref name="Tags"/>), and the <paramref name="Facts"/> of both.
    /// </summary>
    public sealed record Statement(
        IReadOnlyCollection<Line> Lines,
        IReadOnlyDictionary<Guid, string> Tags,
        IReadOnlyCollection<FinancialFact> Facts
    )
    {
        public static Statement None { get; } = new([], new Dictionary<Guid, string>(), []);
    }

    /// <summary>
    /// One sum per exact period and unit, from the newest report that states the period in any fact given: a report
    /// that restates the period decides it, so when it gives no sum the period has none, and a report stored twice
    /// decides through its copy that stores anchors (<see cref="DecidingReport"/>). A year a report dates below a later
    /// year, with none a year after it, is misdated and states nothing. A report's lines anchored under the add-backs
    /// are the parts, and the sum stands only when:
    /// <list type="bullet">
    /// <item>no line of the report is anchored over an add-back without being a part (Safran FY2025 bundles
    /// provisions with depreciation in one line), and no part is anchored over a concept another part sits under;</item>
    /// <item>at least two parts state a charge, none is negative, and no two state the same amount;</item>
    /// <item>the report states no figure of the alias, of an IFRS add-back part of it or of the IFRS lines that include
    /// impairment (<paramref name="statingFacts"/>), and no part is named for something other than depreciation;</item>
    /// <item>no newer report restates a year the report states with other parts and another total: the company changed
    /// what it adds back, so the years only the older report states are on a basis it left (Zalaris's FY2024 report
    /// adds back 49.6M of contract-cost amortisation for FY2024, its FY2025 report restates FY2024 without it, so
    /// FY2023 has no sum);</item>
    /// <item>no wider add-back of the report is named for depreciation or amortisation (Viridien nets the charge it
    /// capitalises on such a line, so its parts read about 7% above the charge).</item>
    /// </list>
    /// A sum is plain depreciation and amortization only when every part is anchored under the plain add-back, none is
    /// named for impairment, and the report proves the parts leave impairment out: either they add up to its own lines
    /// of the expense (<paramref name="statement"/>), or it adds back impairment of the assets depreciation writes down
    /// on lines of their own (<paramref name="impairmentFacts"/>, or a line under the impairment branch not named for
    /// receivables, inventories, financial assets or investments) that cover all such impairment it states. Otherwise
    /// impairment may sit inside a part (Worldline FY2025 anchors its 4,937M "impairment of long-term assets /
    /// amortisation of customer relationships" under the plain add-back; EMGS FY2025 adds back 3,274K of the 4,092K
    /// impairment it states and the rest in its multi-client amortisation), so the sum includes impairment, and then
    /// stands only when no such impairment is added back beside it.
    /// </summary>
    public static List<FinancialFact> Sums(
        IReadOnlyCollection<Line> lines,
        IReadOnlyCollection<FinancialFact> lineFacts,
        IReadOnlyCollection<FinancialFact> statingFacts,
        IReadOnlyCollection<FinancialFact> impairmentFacts,
        Statement statement
    ) => SumsAndRestated(lines, lineFacts, statingFacts, impairmentFacts, statement).Sums;

    /// <summary>
    /// <see cref="Sums"/>, with the periods it leaves empty because a newer report restates a year with other parts and
    /// another total: the company changed what it adds back, so no other route may fill those periods either.
    /// </summary>
    public static (
        List<FinancialFact> Sums,
        List<(Guid IssuerId, DateOnly Start, DateOnly End, string Unit)> Restated
    ) SumsAndRestated(
        IReadOnlyCollection<Line> lines,
        IReadOnlyCollection<FinancialFact> lineFacts,
        IReadOnlyCollection<FinancialFact> statingFacts,
        IReadOnlyCollection<FinancialFact> impairmentFacts,
        Statement statement
    )
    {
        var linesByDocument = lines.ToLookup(line => line.DocumentId);
        var misdated = MisdatedYears([.. lineFacts, .. statingFacts, .. impairmentFacts]);
        bool Dated(FinancialFact fact) =>
            IsConsolidatedDuration(fact) && !misdated.Contains(Key(fact));
        var stating = statingFacts.Where(Dated).Select(Key).ToHashSet();
        var impairments = impairmentFacts.Where(Dated).ToLookup(Key, f => f.Value);
        var lineFactsByReport = lineFacts.Where(Dated).ToLookup(Key);
        var statementLines = statement.Lines.ToLookup(line => line.DocumentId);
        var statementFacts = statement.Facts.Where(Dated).ToLookup(Key);
        var periodsByReport = lineFactsByReport.Select(g => g.Key).ToLookup(key => key.DocumentId);
        var stated = lineFacts.Concat(statingFacts).Concat(impairmentFacts).ToList();
        var figures = DecidingReport.FiguresOf(stated.Where(IsConsolidatedDuration));
        var deciding = stated
            .Where(f => f.DocumentId != null && Dated(f))
            .GroupBy(f => (f.EquityIssuerId, f.PeriodStart, f.PeriodEnd, f.Unit))
            .ToDictionary(
                period => period.Key,
                period => Key(DecidingReport.Of(period, linesByDocument.Contains, figures))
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

        List<StatedLine> StatedOf(ReportPeriod key) =>
            StatedLines(statement, statementLines, statementFacts, key);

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

        var restated = new List<(Guid IssuerId, DateOnly Start, DateOnly End, string Unit)>();
        var sums = deciding
            .Select(period =>
            {
                var key = period.Value;
                if (RestatedWithOtherParts(key, period.Key.EquityIssuerId))
                {
                    restated.Add(period.Key);
                    return null;
                }
                return Sum(
                    linesByDocument[key.DocumentId].ToDictionary(line => line.ConceptId),
                    FactsOf(key),
                    stating.Contains(key),
                    impairments[key].ToList(),
                    StatedOf(key)
                );
            })
            .OfType<FinancialFact>()
            .ToList();
        return (sums, restated);
    }

    // What one report states beside its add-backs: its company lines and the IFRS concepts, each with its latest value.
    internal static List<StatedLine> StatedLines(
        Statement statement,
        ILookup<Guid, Line> statementLines,
        ILookup<ReportPeriod, FinancialFact> statementFacts,
        ReportPeriod key
    )
    {
        var companyLines = statementLines[key.DocumentId].ToDictionary(line => line.ConceptId);
        return statementFacts[key]
            .GroupBy(f => f.FinancialConceptId)
            .Select(concept =>
            {
                var value = Latest(concept).Value;
                if (companyLines.TryGetValue(concept.Key, out var line))
                    return new StatedLine(line, value, false);
                if (!statement.Tags.TryGetValue(concept.Key, out var tag))
                    return (StatedLine?)null;
                var own = new Line(
                    key.DocumentId,
                    concept.Key,
                    tag,
                    new HashSet<string> { tag },
                    new HashSet<string>()
                );
                return new StatedLine(own, value, true);
            })
            .OfType<StatedLine>()
            .ToList();
    }

    private static bool IsPart(Line line) =>
        line.Under.Any(tag => PlainTree.Contains(tag) || tag == WithImpairmentTag);

    internal static FinancialFact Latest(IEnumerable<FinancialFact> facts) =>
        facts.OrderByDescending(f => f.FiledDate).First();

    private static FinancialFact Sum(
        Dictionary<Guid, Line> reportLines,
        Dictionary<Guid, FinancialFact> facts,
        bool reportStatesTheCharge,
        List<decimal> impairmentValues,
        List<StatedLine> stated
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
        if (
            stated.Any(line =>
                line.Value != 0m
                && !parts.Contains(line.Line.ConceptId)
                && AddsBackTheCharge(line.Line)
            )
        )
            return null;

        var charge = values.Sum();
        var separateImpairment = facts
            .Keys.Where(id => !parts.Contains(id) && StatesAssetImpairment(LineOf(id)))
            .Select(id => facts[id].Value)
            .Concat(impairmentValues)
            .ToList();
        var withImpairment =
            mixed.Count > 0
            || parts.Any(id => NamesImpairment.IsMatch(ConceptNames.Squeezed(LineOf(id).Name)))
            || !(
                AddsUpToTheExpense(charge, stated)
                || CoversTheImpairment(separateImpairment, stated, charge)
            );
        if (withImpairment && separateImpairment.Any(v => v != 0m))
            return null;

        var stating = Latest(parts.Select(id => facts[id]));
        var sum = stating.RestampedAsComputed(stating.FiscalYear, stating.FiscalPeriod);
        sum.FinancialConceptId = withImpairment
            ? DepreciationTotal.ImpairmentInclusiveSumConceptId
            : DepreciationTotal.ConceptId;
        sum.Value = charge;
        return sum;
    }

    // One line a report states beside its add-backs, a company line or the IFRS concept itself.
    internal readonly record struct StatedLine(Line Line, decimal Value, bool IsConcept);

    // The rounding a sum of reported figures may carry: a thousandth of the charge.
    internal static decimal Rounding(decimal charge) => charge * 0.001m;

    private static bool Agrees(decimal figure, decimal charge) =>
        Math.Abs(figure - charge) <= Rounding(charge);

    // True when the parts add up to the report's own lines of the expense: its company lines, the IFRS concepts, or
    // both (EMGS FY2023: 2.808M + 0.553M + 3.707M).
    internal static bool AddsUpToTheExpense(decimal charge, List<StatedLine> stated)
    {
        var expense = stated.Where(line => IsExpense(line.Line)).ToList();
        if (expense.Count == 0)
            return false;
        return expense
            .GroupBy(line => line.IsConcept)
            .Select(group => group.Sum(line => line.Value))
            .Append(expense.Sum(line => line.Value))
            .Any(total => Agrees(total, charge));
    }

    // True when the impairment the parts' report adds back apart covers all the impairment it states (Brinova FY2024:
    // 10.1M beside 10.1M), not when some of it is left to sit inside a part (EMGS FY2025: 3,274K of 4,092K).
    private static bool CoversTheImpairment(
        List<decimal> separateImpairment,
        List<StatedLine> stated,
        decimal charge
    )
    {
        if (separateImpairment.Count == 0)
            return false;
        var impairment = stated.Where(line => StatesImpairment(line.Line)).Sum(line => line.Value);
        return separateImpairment.Sum() >= impairment - Rounding(charge);
    }

    private static bool IsExpense(Line line) =>
        line.Under.Any(ExpenseTags.Contains)
        && !line.Under.Any(IncludesImpairment)
        && !NamesImpairment.IsMatch(ConceptNames.Squeezed(line.Name))
        && !NotDepreciation.IsMatch(line.Name ?? "");

    internal static bool StatesImpairment(Line line) =>
        line.Under.Any(StatedImpairmentTags.Contains)
        && !line.Under.Contains(ExpenseWithImpairmentTag)
        && !NamesOtherImpairment.IsMatch(ConceptNames.Squeezed(line.Name));

    internal static bool StatesAssetImpairment(Line line) =>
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

    // A report's year below a later year, with none a year after it, is misdated, so its figures neither decide nor sum
    // it: Oxford Instruments' FY2024 report dates comparatives 2021-22 that hold 2022-23. Shorter periods are left
    // alone, as a report may state consecutive quarters.
    internal static HashSet<ReportPeriod> MisdatedYears(IEnumerable<FinancialFact> facts)
    {
        var years = facts
            .Where(fact => IsConsolidatedDuration(fact) && IsYear(Key(fact)))
            .Select(Key)
            .ToHashSet();
        var byReport = years.ToLookup(year => year.DocumentId);
        return years
            .Where(year =>
            {
                var later = byReport[year.DocumentId].Where(other => other.End > year.End).ToList();
                return later.Count > 0
                    && !later.Any(other => IsAYear(other.End.DayNumber - year.End.DayNumber));
            })
            .ToHashSet();
    }

    internal static bool IsYear(ReportPeriod period) =>
        IsAYear(period.End.DayNumber - period.Start.DayNumber);

    private static bool IsAYear(int days) =>
        days >= FiscalPeriodSpanDays.MinAnnual && days <= FiscalPeriodSpanDays.MaxAnnual;

    internal static ReportPeriod Key(FinancialFact fact) =>
        new(fact.DocumentId ?? Guid.Empty, fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    internal readonly record struct ReportPeriod(
        Guid DocumentId,
        DateOnly Start,
        DateOnly End,
        string Unit
    );

    internal static bool IsConsolidatedDuration(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Duration
        && fact.DimensionsKey == ""
        && Span(fact) is > 0 and <= FiscalPeriodSpanDays.MaxAnnual;

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
}
