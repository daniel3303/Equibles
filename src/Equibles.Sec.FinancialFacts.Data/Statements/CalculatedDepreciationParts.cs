using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.ReportedDepreciationParts;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The depreciation and amortization an ESEF report proves in its calculation linkbase: a cash-flow or income
/// statement block whose arcs tie out to the parent and whose depreciation and amortisation lines are all of the charge
/// the report states in parts (Schneider FY2025: 871M and 781M under the add-back, 53M of impairment beside them in
/// the same block, 1,705M including it; EMGS FY2025: 2.355M, 2.388M and 1.782M on the income statement, 6.525M; Kesko
/// FY2025: 359.1M and 239.1M, 598.2M including the impairment its second line holds). The arcs prove which lines make
/// up a total, never that the company lines are all the charge, so a block gives a sum only when the rules in
/// <see cref="Sums"/> hold and any doubt leaves the period empty. <see cref="ReportedDepreciationParts"/> reads the
/// periods whose lines are anchored under the add-backs, and <see cref="DepreciationTotal"/> reads this route only for
/// the periods that leaves empty.
/// </summary>
public static class CalculatedDepreciationParts
{
    private static readonly string[] CashFlowIfrsTags =
    [
        "AdjustmentsForDepreciationExpense",
        "AdjustmentsForAmortisationExpense",
        "AdjustmentsForAmortizationExpense",
    ];

    private static readonly string[] ExpenseIfrsTags =
    [
        "DepreciationExpense",
        "AmortisationExpense",
        "AmortizationExpense",
        "DepreciationPropertyPlantAndEquipment",
        "DepreciationRightofuseAssets",
        "DepreciationInvestmentProperty",
        "AmortisationIntangibleAssetsOtherThanGoodwill",
    ];

    // The IFRS lines that are depreciation alone, so a part among them proves the block holds depreciation, not only
    // the amortisation of acquired intangibles (abrdn FY2025).
    private static readonly HashSet<string> DepreciationOnlyTags =
    [
        "AdjustmentsForDepreciationExpense",
        "DepreciationExpense",
        "DepreciationPropertyPlantAndEquipment",
        "DepreciationRightofuseAssets",
        "DepreciationInvestmentProperty",
    ];

    // Expenses by function hold depreciation inside them, so an income-statement block that adds one cannot show the
    // depreciation lines to be the charge.
    private static readonly HashSet<string> FunctionOfExpenseTags =
    [
        "GrossProfit",
        "CostOfSales",
        "DistributionCosts",
        "AdministrativeExpense",
        "SellingGeneralAndAdministrativeExpense",
        "SellingExpense",
        "SalesAndMarketingExpense",
        "GeneralAndAdministrativeExpense",
        "OtherExpenseByFunction",
        "ResearchAndDevelopmentExpense",
    ];

    // A report that states both halves of one IFRS pair is folded by DepreciationTotal already.
    private static readonly (string[] Depreciation, string[] Amortization)[] Pairs =
    [
        (
            ["AdjustmentsForDepreciationExpense"],
            ["AdjustmentsForAmortisationExpense", "AdjustmentsForAmortizationExpense"]
        ),
        (["DepreciationExpense"], ["AmortisationExpense", "AmortizationExpense"]),
    ];

    /// <summary>The IFRS lines either route adds as a part, for a loader to find the blocks that hold them.</summary>
    public static IReadOnlyList<string> IfrsPartTags { get; } =
    [.. CashFlowIfrsTags, .. ExpenseIfrsTags];

    /// <summary>The IFRS concepts a company line is anchored under to be a part of either route.</summary>
    public static IReadOnlyList<string> CompanyPartTags { get; } =
    [.. TreeTags, .. ExpenseTags, ExpenseWithImpairmentTag];

    /// <summary>
    /// Every IFRS tag a loader must name an anchor of a block's company line with, beyond the parts: the lines of
    /// expense by function and the wider add-backs, which the rules refuse a block for.
    /// </summary>
    public static IReadOnlyList<string> RuleTags { get; } =
    [
        .. CompanyPartTags,
        .. FunctionOfExpenseTags,
        .. OtherAddBackTags,
        .. StatementTags,
        .. IfrsPartTags,
    ];

    private sealed record Route(
        bool Expense,
        IReadOnlySet<string> IfrsParts,
        IReadOnlySet<string> CompanyParts
    );

    private static readonly Route CashFlow = new(
        false,
        CashFlowIfrsTags.ToHashSet(),
        TreeTags.ToHashSet()
    );

    private static readonly Route Expense = new(
        true,
        ExpenseIfrsTags.ToHashSet(),
        new HashSet<string>([.. ExpenseTags, ExpenseWithImpairmentTag])
    );

    private static readonly HashSet<string> BundleTags =
    [
        .. TreeTags,
        .. ExpenseTags,
        ExpenseWithImpairmentTag,
    ];

    // What one block gives: the total, whether it leaves impairment out, and the lines it adds.
    private sealed record Candidate(
        Route Route,
        bool Plain,
        decimal Value,
        IReadOnlySet<Guid> Parts,
        IReadOnlyList<FinancialFact> PartFacts
    );

    /// <summary>
    /// One sum per exact year and unit, from the newest report that states the year in any fact given: a report that
    /// restates the year decides it, so when it stores no calculation arcs or its blocks prove nothing the year has
    /// none, and a report stored twice decides through its copy that stores arcs (<see cref="DecidingReport"/>). A
    /// year a report dates below a later year, with none a year after it, is misdated and states nothing
    /// (<see cref="ReportedDepreciationParts.Sums"/>). A report that states the alias, a line that includes
    /// impairment, or both IFRS parts of one pair gives none: the fold reads those. Otherwise each block of the
    /// deciding report is read two ways, as the cash-flow add-backs or as the income-statement lines of the expense,
    /// and gives a sum only when:
    /// <list type="bullet">
    /// <item>it ties out (<see cref="CalculationBlock.Tie"/>), at least two parts state a charge, none is negative and
    /// all add with one sign;</item>
    /// <item>every part the report states sits in the block: no line of the route is stated beside it, and no company
    /// line that bundles the charge is a child that is not a part (Safran: "provisions, depreciation and
    /// amortisation");</item>
    /// <item>an income-statement block holds no expense by function, whose lines hold depreciation inside them, and a
    /// cash-flow block no other add-back named for the charge;</item>
    /// <item>at least one part is depreciation: abrdn FY2025's block holds only the amortisation and impairment of
    /// acquired intangibles inside "total administrative and other expenses", a slice of the charge;</item>
    /// <item>no part is named for provisions, financing or a discontinued operation.</item>
    /// </list>
    /// The sum is plain depreciation and amortization when the parts leave out impairment: an income-statement block
    /// without a line that includes it, or a cash-flow block whose parts add up to the expense the report states or sit
    /// beside impairment add-backs, at least one, that cover all the impairment it states. Otherwise it adds the impairment
    /// the block holds beside the parts and is labelled as including it. Blocks rank income statement before cash
    /// flow and plain before inclusive, and a restated year whose newer report gives other parts and another total
    /// leaves the older report's years empty.
    /// </summary>
    /// <param name="blocks">The calculation blocks of every report that holds one.</param>
    /// <param name="ifrsTagById">The tag of every IFRS concept the blocks and facts name.</param>
    /// <param name="lines">The company concepts of the blocks as each report anchors them, anchored or not.</param>
    /// <param name="facts">The facts of every concept of a block, of the route's IFRS parts and of the concepts that
    /// state the charge in another form (<paramref name="statingConceptIds"/>).</param>
    /// <param name="statingConceptIds">The concepts that state the charge whole: the alias and the lines that
    /// include impairment.</param>
    /// <param name="statementLines">The company lines each report anchors under the expense, the impairment or the
    /// wider add-backs outside its blocks: impairment stated only in a note still keeps a sum from reading as plain.
    /// Their facts are in <paramref name="facts"/>.</param>
    public static List<FinancialFact> Sums(
        IReadOnlyCollection<CalculationBlock> blocks,
        IReadOnlyDictionary<Guid, string> ifrsTagById,
        IReadOnlyCollection<Line> lines,
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlySet<Guid> statingConceptIds,
        IReadOnlyCollection<Line> statementLines = null
    )
    {
        var blocksByDocument = blocks.ToLookup(block => block.DocumentId);
        var misdated = MisdatedYears(facts);
        bool Dated(FinancialFact fact) =>
            fact.DocumentId != null
            && IsConsolidatedDuration(fact)
            && IsYear(Key(fact))
            && !misdated.Contains(Key(fact));
        var dated = facts.Where(Dated).ToList();
        var factsByReport = dated.ToLookup(Key);
        var lineByConcept = lines
            .GroupBy(line => (line.DocumentId, line.ConceptId))
            .ToDictionary(g => g.Key, g => g.First());
        var statedLines = lines
            .Concat(statementLines ?? [])
            .Where(BearsOnASum)
            .DistinctBy(line => (line.DocumentId, line.ConceptId))
            .ToList();
        var statementLineIds = statedLines.Select(line => line.ConceptId).ToHashSet();
        var statementTags = ifrsTagById
            .Where(pair => StatementTags.Contains(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var statement = new Statement(
            statedLines,
            statementTags,
            dated
                .Where(f =>
                    statementLineIds.Contains(f.FinancialConceptId)
                    || statementTags.ContainsKey(f.FinancialConceptId)
                )
                .ToList()
        );
        var statementLookup = statedLines.ToLookup(line => line.DocumentId);
        var statementFacts = statement.Facts.ToLookup(Key);
        var figures = DecidingReport.FiguresOf(facts.Where(IsConsolidatedDuration));
        var deciding = dated
            .GroupBy(f => (f.EquityIssuerId, f.PeriodStart, f.PeriodEnd, f.Unit))
            .ToDictionary(
                period => period.Key,
                period => Key(DecidingReport.Of(period, blocksByDocument.Contains, figures))
            );
        var periodsByReport = factsByReport.Select(g => g.Key).ToLookup(key => key.DocumentId);
        var results = new Dictionary<ReportPeriod, Candidate>();

        Candidate ResultOf(ReportPeriod key)
        {
            if (!results.TryGetValue(key, out var result))
            {
                result = Read(
                    key,
                    blocksByDocument[key.DocumentId].OrderBy(b => b.Role, StringComparer.Ordinal),
                    ifrsTagById,
                    lineByConcept,
                    factsByReport[key].ToList(),
                    statingConceptIds,
                    StatedLines(statement, statementLookup, statementFacts, key)
                );
                results[key] = result;
            }
            return result;
        }

        bool RestatedWithOtherParts(ReportPeriod key, Guid issuerId) =>
            periodsByReport[key.DocumentId]
                .Where(period => period.Unit == key.Unit)
                .Any(period =>
                {
                    var newest = deciding[(issuerId, period.Start, period.End, period.Unit)];
                    if (newest.DocumentId == key.DocumentId)
                        return false;
                    var theirs = ResultOf(newest);
                    var ours = ResultOf(period);
                    return theirs != null
                        && ours != null
                        && !theirs.Parts.SetEquals(ours.Parts)
                        && theirs.Value != ours.Value;
                });

        return deciding
            .Where(period => blocksByDocument.Contains(period.Value.DocumentId))
            .Select(period =>
            {
                var key = period.Value;
                var result = ResultOf(key);
                if (result == null || RestatedWithOtherParts(key, period.Key.EquityIssuerId))
                    return null;
                var stating = Latest(result.PartFacts);
                var sum = stating.Restamped(stating.FiscalYear, stating.FiscalPeriod);
                sum.FinancialConceptId = result.Plain
                    ? DepreciationTotal.ConceptId
                    : DepreciationTotal.ImpairmentInclusiveSumConceptId;
                sum.Value = result.Value;
                return sum;
            })
            .OfType<FinancialFact>()
            .ToList();
    }

    // The block of one report and year that decides its sum: income statement before cash flow, plain before inclusive.
    // Two blocks of the best kind that disagree leave the year empty.
    private static Candidate Read(
        ReportPeriod key,
        IEnumerable<CalculationBlock> reportBlocks,
        IReadOnlyDictionary<Guid, string> ifrsTagById,
        Dictionary<(Guid DocumentId, Guid ConceptId), Line> lineByConcept,
        List<FinancialFact> facts,
        IReadOnlySet<Guid> statingConceptIds,
        List<StatedLine> stated
    )
    {
        var latest = facts
            .GroupBy(f => f.FinancialConceptId)
            .ToDictionary(g => g.Key, g => Latest(g));
        if (
            latest.Keys.Any(statingConceptIds.Contains)
            || StatesAWholePair(latest.Keys, ifrsTagById)
        )
            return null;
        var values = facts
            .GroupBy(f => f.FinancialConceptId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyCollection<decimal>)[.. g.Select(f => f.Value)]
            );

        Line LineOf(Guid conceptId) =>
            ifrsTagById.ContainsKey(conceptId)
                ? null
                : lineByConcept.GetValueOrDefault((key.DocumentId, conceptId))
                    ?? new Line(
                        key.DocumentId,
                        conceptId,
                        "",
                        new HashSet<string>(),
                        new HashSet<string>()
                    );

        var candidates = reportBlocks
            .SelectMany(block =>
                new[] { Expense, CashFlow }
                    .Select(route =>
                        Evaluate(route, block, ifrsTagById, LineOf, values, latest, stated)
                    )
                    .OfType<Candidate>()
            )
            .ToList();
        foreach (var plain in new[] { true, false })
        {
            foreach (var route in new[] { Expense, CashFlow })
            {
                var best = candidates.Where(c => c.Plain == plain && c.Route == route).ToList();
                if (best.Count > 0)
                    return best.Select(c => c.Value).Distinct().Count() == 1 ? best[0] : null;
            }
        }
        return null;
    }

    private static bool StatesAWholePair(
        IEnumerable<Guid> concepts,
        IReadOnlyDictionary<Guid, string> ifrsTagById
    )
    {
        var tags = concepts.Select(id => ifrsTagById.GetValueOrDefault(id)).ToHashSet();
        return Pairs.Any(pair =>
            pair.Depreciation.Any(tags.Contains) && pair.Amortization.Any(tags.Contains)
        );
    }

    private static Candidate Evaluate(
        Route route,
        CalculationBlock block,
        IReadOnlyDictionary<Guid, string> ifrsTagById,
        Func<Guid, Line> lineOf,
        Dictionary<Guid, IReadOnlyCollection<decimal>> values,
        Dictionary<Guid, FinancialFact> latest,
        List<StatedLine> stated
    )
    {
        var terms = block.Tie(id =>
            values.TryGetValue(id, out var own) ? own : (IReadOnlyCollection<decimal>)[]
        );
        if (terms == null)
            return null;

        bool IsIfrs(Guid id) => ifrsTagById.ContainsKey(id);
        string NameOf(Guid id) => IsIfrs(id) ? ifrsTagById[id] : lineOf(id).Name;
        bool IsPartConcept(Guid id) =>
            IsIfrs(id)
                ? route.IfrsParts.Contains(ifrsTagById[id])
                : lineOf(id).Under.Any(route.CompanyParts.Contains);

        var parts = terms.Where(term => IsPartConcept(term.ConceptId)).ToList();
        if (parts.Count == 0)
            return null;
        var partIds = parts.Select(part => part.ConceptId).ToHashSet();
        var others = terms.Where(term => !partIds.Contains(term.ConceptId)).ToList();
        var charges = parts.Where(part => part.Value != 0m).ToList();
        if (charges.Count < 2 || parts.Any(part => part.Value < 0m))
            return null;
        var sign = Math.Sign(parts[0].Weight);
        if (sign == 0 || parts.Any(part => Math.Sign(part.Weight) != sign))
            return null;
        // A part the report states elsewhere than this block means the block holds only some of the charge.
        if (values.Keys.Where(IsPartConcept).Any(id => !partIds.Contains(id)))
            return null;
        if (
            others.Any(term =>
                !IsIfrs(term.ConceptId) && lineOf(term.ConceptId).Over.Any(BundleTags.Contains)
            )
        )
            return null;
        if (route.Expense && others.Any(term => IsFunctionOfExpense(term.ConceptId)))
            return null;
        if (!route.Expense && others.Any(term => AddsBackTheChargeAside(term.ConceptId)))
            return null;
        if (!parts.Any(part => IsDepreciation(part.ConceptId)))
            return null;
        if (parts.Any(part => NotDepreciation.IsMatch(NameOf(part.ConceptId) ?? "")))
            return null;

        var charge = charges.Sum(part => part.Value);
        var mixed = parts.Any(part =>
            !IsIfrs(part.ConceptId)
            && (
                IsMixedAnchor(route, lineOf(part.ConceptId))
                || NamesImpairmentLine(lineOf(part.ConceptId))
            )
        );
        var impairmentTerms = others
            .Where(term => IsImpairmentTerm(term.ConceptId))
            .Where(term =>
                !NamesOtherImpairment.IsMatch(ConceptNames.Squeezed(NameOf(term.ConceptId)))
            )
            .ToList();
        var impairment = impairmentTerms.Sum(term => term.Weight * term.Value * sign);
        var statedImpairment = stated
            .Where(line => StatesImpairment(line.Line))
            .Sum(line => line.Value);
        var plain =
            !mixed
            && (
                route.Expense
                || AddsUpToTheExpense(charge, stated)
                // An add-back block with no impairment line of its own may hold the impairment inside its parts.
                || impairmentTerms.Count > 0 && impairment >= statedImpairment - Rounding(charge)
            );
        var total = plain ? charge : charge + impairment;
        if (total <= 0m)
            return null;
        return new Candidate(
            route,
            plain,
            total,
            charges.Select(part => part.ConceptId).ToHashSet(),
            [
                .. parts
                    .Where(part => latest.ContainsKey(part.ConceptId))
                    .Select(part => latest[part.ConceptId]),
            ]
        );

        bool IsFunctionOfExpense(Guid id) =>
            IsIfrs(id)
                ? FunctionOfExpenseTags.Contains(ifrsTagById[id])
                : lineOf(id).Under.Any(FunctionOfExpenseTags.Contains);

        bool AddsBackTheChargeAside(Guid id) =>
            !IsIfrs(id)
            && values[id].Any(v => v != 0m)
            && lineOf(id).Under.Any(OtherAddBackTags.Contains)
            && NamesCharge.IsMatch(lineOf(id).Name ?? "");

        bool IsDepreciation(Guid id) =>
            IsIfrs(id)
                ? DepreciationOnlyTags.Contains(ifrsTagById[id])
                : lineOf(id).Under.Any(DepreciationOnlyTags.Contains)
                    || LocalName(lineOf(id).Name)
                        .Contains("Depreciat", StringComparison.OrdinalIgnoreCase);

        bool IsImpairmentTerm(Guid id) =>
            IsIfrs(id)
                ? route.Expense
                    ? StatedImpairmentTags.Contains(ifrsTagById[id])
                    : IsAssetImpairmentTag(ifrsTagById[id])
                : route.Expense
                    ? StatesImpairment(lineOf(id))
                    : StatesAssetImpairment(lineOf(id));
    }

    // The mixed anchors: a cash-flow line only under the add-back that includes impairment, an income-statement line
    // under the expense that includes it or under an impairment loss.
    private static bool IsMixedAnchor(Route route, Line line) =>
        route.Expense
            ? line.Under.Contains(ExpenseWithImpairmentTag)
                || line.Under.Any(StatedImpairmentTags.Contains)
            : line.Under.Contains(WithImpairmentTag) && !line.Under.Any(PlainTree.Contains);

    private static bool NamesImpairmentLine(Line line) =>
        NamesImpairment.IsMatch(ConceptNames.Squeezed(line.Name));

    // A company line's name is its tag, then its label: the local name of the tag is the first word after the prefix.
    private static string LocalName(string name)
    {
        var tag = (name ?? "").Split(' ', 2)[0];
        return tag[(tag.IndexOf(':') + 1)..];
    }
}
