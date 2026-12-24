using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using ConceptRef = Equibles.Sec.FinancialFacts.Data.Statements.FinancialConceptAliases.ConceptRef;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Finds the filings that state a part of revenue under the revenue alias's first-ranked tag beside
/// the total under a later one, which the alias would read as the company's revenue (NetApp fiscal
/// 2026: Revenues 6,237M beside 6,925M of contract revenue, whose cost of 2,026M leaves the stated
/// gross profit of 4,899M). The filing's own figures for the exact period prove the total: revenue
/// less the costs it states is the income it states, to the unit. Nothing is computed for display and
/// nothing carries to another filing or period.
/// <list type="bullet">
/// <item>An operand the filing states with two values proves nothing, and two proven totals settle nothing.</item>
/// <item>Gross profit alone only raises the figure: a retailer's cost of sales can leave out what its
/// other revenue costs, so its gross profit ties to the smaller line.</item>
/// <item>Costs and expenses against one income alone can tie to a part by the size of a line it leaves
/// out, so a second identity or the filing's income statement has to agree.</item>
/// <item>The income statement refuses a total it does not state (<see cref="Settle"/>).</item>
/// <item>Revenue before and after interest expense are both totals, so neither replaces the other.</item>
/// <item>A bank's periods belong to <see cref="BankTopLine"/>.</item>
/// </list>
/// </summary>
public static class RevenueTotalProof
{
    private const string NetOfInterestExpense = "RevenuesNetOfInterestExpense";

    private enum Operand
    {
        CostOfRevenue,
        CostsAndExpenses,
        OperatingExpenses,
        OperatingIncome,
        Nonoperating,
        PretaxIncome,
        GrossProfit,
        IfrsCostOfSales,
        IfrsGrossProfit,
        NetInterestIncome,
        NoninterestIncome,
    }

    private static readonly Dictionary<(FactTaxonomy Taxonomy, string Tag), Operand> OperandByTag =
        new()
        {
            [(FactTaxonomy.UsGaap, "CostOfRevenue")] = Operand.CostOfRevenue,
            [(FactTaxonomy.UsGaap, "CostOfGoodsAndServicesSold")] = Operand.CostOfRevenue,
            [(FactTaxonomy.UsGaap, "CostOfGoodsSold")] = Operand.CostOfRevenue,
            [(FactTaxonomy.UsGaap, "CostOfServices")] = Operand.CostOfRevenue,
            [
                (
                    FactTaxonomy.UsGaap,
                    "CostOfGoodsAndServiceExcludingDepreciationDepletionAndAmortization"
                )
            ] = Operand.CostOfRevenue,
            [(FactTaxonomy.UsGaap, "CostOfRealEstateRevenue")] = Operand.CostOfRevenue,
            [(FactTaxonomy.UsGaap, "DirectOperatingCosts")] = Operand.CostOfRevenue,
            [(FactTaxonomy.UsGaap, "CostsAndExpenses")] = Operand.CostsAndExpenses,
            [(FactTaxonomy.UsGaap, "OperatingExpenses")] = Operand.OperatingExpenses,
            [(FactTaxonomy.UsGaap, "OperatingIncomeLoss")] = Operand.OperatingIncome,
            [(FactTaxonomy.UsGaap, "NonoperatingIncomeExpense")] = Operand.Nonoperating,
            [
                (
                    FactTaxonomy.UsGaap,
                    "IncomeLossFromContinuingOperationsBeforeIncomeTaxesExtraordinaryItemsNoncontrollingInterest"
                )
            ] = Operand.PretaxIncome,
            [
                (
                    FactTaxonomy.UsGaap,
                    "IncomeLossFromContinuingOperationsBeforeIncomeTaxesMinorityInterestAndIncomeLossFromEquityMethodInvestments"
                )
            ] = Operand.PretaxIncome,
            [(FactTaxonomy.UsGaap, "GrossProfit")] = Operand.GrossProfit,
            [(FactTaxonomy.IfrsFull, "CostOfSales")] = Operand.IfrsCostOfSales,
            [(FactTaxonomy.IfrsFull, "GrossProfit")] = Operand.IfrsGrossProfit,
            [(FactTaxonomy.UsGaap, "InterestIncomeExpenseNet")] = Operand.NetInterestIncome,
            [(FactTaxonomy.UsGaap, "NoninterestIncome")] = Operand.NoninterestIncome,
        };

    /// <summary>The revenue alias's own tags, in rank order.</summary>
    public static IReadOnlyList<ConceptRef> RevenueConcepts { get; } =
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var concepts)
            ? concepts
            : [];

    /// <summary>The tags whose facts a caller loads beside revenue to judge it.</summary>
    public static IReadOnlyList<(FactTaxonomy Taxonomy, string Tag)> EvidencePairs { get; } =
        OperandByTag.Keys.ToList();

    /// <summary>
    /// The filings and periods of <paramref name="revenue"/> that state more than one revenue figure, the
    /// only ones to judge. The slices <see cref="RevenueSlices"/> drops are no candidates.
    /// </summary>
    public static List<IGrouping<RevenueFiling, FinancialFact>> Competing(
        IReadOnlyCollection<FinancialFact> revenue
    ) => Filings(WithoutSlices(revenue)).Where(HoldsTwoFigures).ToList();

    /// <summary>
    /// What the figures of <paramref name="competing"/> filings prove, before the income statements are
    /// asked (<see cref="Settle"/>). <paramref name="evidence"/> holds the facts of
    /// <see cref="EvidencePairs"/>.
    /// </summary>
    public static List<RevenueTotalClaim> Claims(
        IEnumerable<IGrouping<RevenueFiling, FinancialFact>> competing,
        IReadOnlyCollection<FinancialFact> evidence,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById
    )
    {
        var evidenceByFiling = Filings(evidence).ToDictionary(g => g.Key, g => g.ToList());
        return competing
            .Select(filing =>
                evidenceByFiling.TryGetValue(filing.Key, out var figures)
                    ? Claim(filing, figures, conceptsById)
                    : null
            )
            .OfType<RevenueTotalClaim>()
            .ToList();
    }

    private static RevenueTotalClaim Claim(
        IGrouping<RevenueFiling, FinancialFact> filing,
        IReadOnlyCollection<FinancialFact> figures,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById
    )
    {
        var operands = Operands(figures, conceptsById);
        // The bank rule sums these two wherever one filing states both.
        if (
            operands.Contains(Operand.NetInterestIncome)
            && operands.Contains(Operand.NoninterestIncome)
        )
            return null;

        var candidates = filing
            .Where(f => conceptsById.ContainsKey(f.FinancialConceptId))
            .Select(f => (Fact: f, Rank: RankOf(conceptsById[f.FinancialConceptId])))
            .Where(c => c.Rank >= 0)
            .OrderBy(c => c.Rank)
            .ThenBy(c => c.Fact.Value)
            .ToList();
        var values = candidates.Select(c => c.Fact.Value).ToHashSet();
        if (values.Count < 2)
            return null;

        var implied = Implied(operands, values);
        var proven = values.Where(implied.ContainsValue).ToList();
        if (proven.Count != 1)
            return null;
        var total = proven[0];
        var part = candidates[0].Fact.Value;
        if (total == part)
            return null;

        var identities = implied
            .Where(i => i.Value == total)
            .Aggregate(RevenueIdentities.None, (all, i) => all | i.Key);
        if (total < part && identities == RevenueIdentities.GrossProfit)
            return null;
        var winner = candidates.First(c => c.Fact.Value == total);
        // A tag the filing states at two figures names neither of them as the total.
        if (candidates.Any(c => c.Rank == winner.Rank && c.Fact.Value != total))
            return null;
        var parts = candidates.Where(c => c.Rank < winner.Rank).ToList();
        if (
            parts.Any(c => IsNetOfInterest(c.Fact))
            || (
                total < part
                && candidates.Any(c => c.Fact.Value == total && IsNetOfInterest(c.Fact))
            )
        )
            return null;

        // An identity that adds up to a figure the filing states nowhere questions the one that ties.
        // Two that agree on it are a revenue of their own.
        var contradicting = implied.Values.Where(value => value != total).ToList();
        if (contradicting.Count != contradicting.Distinct().Count())
            return null;
        return new RevenueTotalClaim(
            filing.Key,
            candidates[0].Fact.FinancialConceptId,
            parts.Select(c => c.Fact.FinancialConceptId).ToHashSet(),
            winner.Fact.FinancialConceptId,
            part,
            total,
            identities,
            contradicting.Count > 0
                || identities
                    is RevenueIdentities.CostsAndExpenses
                        or RevenueIdentities.PretaxIncome
                        or RevenueIdentities.OperatingExpensesAlone
        );

        bool IsNetOfInterest(FinancialFact fact) =>
            conceptsById[fact.FinancialConceptId].Tag == NetOfInterestExpense;
    }

    private static ILookup<Operand, decimal> Operands(
        IEnumerable<FinancialFact> figures,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById
    ) =>
        figures
            .Where(f => conceptsById.ContainsKey(f.FinancialConceptId))
            .ToLookup(f => OperandByTag[conceptsById[f.FinancialConceptId]], f => f.Value);

    // The revenue each identity the filing states whole comes to.
    private static Dictionary<RevenueIdentities, decimal> Implied(
        ILookup<Operand, decimal> operands,
        IReadOnlySet<decimal> candidates
    )
    {
        // An operand stated with two values (two cost tags that differ) is no operand.
        decimal? One(Operand operand)
        {
            var stated = operands[operand].Distinct().Take(2).ToList();
            return stated.Count == 1 ? stated[0] : null;
        }

        var cost = One(Operand.CostOfRevenue);
        var costsAndExpenses = One(Operand.CostsAndExpenses);
        var operatingExpenses = One(Operand.OperatingExpenses);
        var operatingIncome = One(Operand.OperatingIncome);
        var nonoperating = One(Operand.Nonoperating);
        var pretax = One(Operand.PretaxIncome);
        var implied = new Dictionary<RevenueIdentities, decimal>();
        void Add(RevenueIdentities identity, decimal? revenue)
        {
            if (revenue is { } value)
                implied[identity] = value;
        }

        Add(RevenueIdentities.CostsAndExpenses, operatingIncome + costsAndExpenses);
        Add(RevenueIdentities.PretaxIncome, pretax + costsAndExpenses - nonoperating);
        Add(
            RevenueIdentities.GrossProfit,
            One(Operand.GrossProfit) + cost
                ?? One(Operand.IfrsGrossProfit) + One(Operand.IfrsCostOfSales)
        );

        // Operating expenses that already hold the cost of revenue would count it twice and prove a
        // figure above the total: revenue 100, expenses 80 with a cost of 30 inside, income 20.
        var twoSteps = operatingIncome + cost + operatingExpenses;
        if (
            twoSteps is { } total
            && operatingExpenses != costsAndExpenses
            && !candidates.Any(value => value - operatingExpenses == operatingIncome)
            && implied.Values.All(value => value == total)
        )
            implied[RevenueIdentities.CostOfRevenueAndOperatingExpenses] = total;

        // Where the filing states no other cost, its operating expenses are all of them, unless a
        // gross profit or the pretax income says otherwise.
        if (
            !operands.Contains(Operand.CostOfRevenue)
            && !operands.Contains(Operand.CostsAndExpenses)
            && !operands.Contains(Operand.GrossProfit)
            && (pretax == null || nonoperating == null || operatingIncome + nonoperating == pretax)
        )
            Add(RevenueIdentities.OperatingExpensesAlone, operatingIncome + operatingExpenses);
        return implied;
    }

    /// <summary>
    /// The verdict over <paramref name="claims"/>: each filing's income statements are asked first, then
    /// a fiscal year keeps today's figures where correcting it would lose one (<see cref="Hold"/>).
    /// <paramref name="statements"/> are the income statements of the claims' filings, and
    /// <paramref name="revenue"/> the issuers' whole revenue history.
    /// </summary>
    public static RevenueTotals Settle(
        IReadOnlyCollection<RevenueTotalClaim> claims,
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> statements,
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)> sharedFilings = null
    ) =>
        new(
            Hold(
                claims
                    .Where(claim =>
                        Ask(claim.Filing, claim.Total, statements, sharedFilings) switch
                        {
                            StatementAnswer.Refused => false,
                            StatementAnswer.Confirmed => true,
                            _ => !claim.NeedsStatement,
                        }
                    )
                    .ToList(),
                Filings(WithoutSlices(revenue))
            )
        );

    /// <summary>
    /// The filings and periods that state a tag <paramref name="totals"/> calls a part elsewhere and are
    /// not corrected themselves. Whether the tag is a part there too decides what may be compared with
    /// the proven totals (<see cref="Weigh"/>).
    /// </summary>
    public static List<IGrouping<RevenueFiling, FinancialFact>> PartReadings(
        RevenueTotals totals,
        IReadOnlyCollection<FinancialFact> revenue
    )
    {
        var corrected = totals.Claims.Select(claim => claim.Filing).ToHashSet();
        var parts = totals
            .Claims.SelectMany(claim =>
                claim.PartConceptIds.Select(tag =>
                    (claim.Filing.IssuerId, claim.Filing.Unit, Tag: tag)
                )
            )
            .ToHashSet();
        return Filings(WithoutSlices(revenue))
            .Where(filing =>
                !corrected.Contains(filing.Key)
                && filing.Any(f => parts.Contains((f.EquityIssuerId, f.Unit, f.FinancialConceptId)))
            )
            .ToList();
    }

    /// <summary>
    /// For each figure of <paramref name="readings"/> under a part's tag, the filings that state the same
    /// figure for the same period under the total's tag: a filer that moves its total from one tag to
    /// the other states one measure (Andersons' first quarter of 2017: 852.016M under SalesRevenueNet,
    /// and under Revenues a year later).
    /// </summary>
    public static ILookup<RevenueFigure, RevenueFiling> Restatements(
        RevenueTotals totals,
        IEnumerable<IGrouping<RevenueFiling, FinancialFact>> readings,
        IReadOnlyCollection<FinancialFact> revenue
    )
    {
        var totalTags = totals
            .Claims.SelectMany(claim =>
                claim.PartConceptIds.Select(tag =>
                    (
                        claim.Filing.IssuerId,
                        claim.Filing.Unit,
                        Part: tag,
                        Total: claim.TotalConceptId
                    )
                )
            )
            .Distinct()
            .ToLookup(pair => (pair.IssuerId, pair.Unit, pair.Part), pair => pair.Total);
        var stated = Filings(revenue)
            .SelectMany(filing =>
                OneFigureTags(filing)
                    .Select(tag => (Filing: filing.Key, ConceptId: tag.Key, Value: tag.Value))
            )
            .ToLookup(x => (PeriodOf(x.Filing), x.ConceptId, x.Value), x => x.Filing);
        return readings
            .SelectMany(filing =>
                OneFigureTags(filing)
                    .SelectMany(tag =>
                        totalTags[(filing.Key.IssuerId, filing.Key.Unit, tag.Key)]
                            .SelectMany(total => stated[(PeriodOf(filing.Key), total, tag.Value)])
                            .Select(witness =>
                                (Figure: new RevenueFigure(filing.Key, tag.Key), Witness: witness)
                            )
                    )
            )
            .Distinct()
            .ToLookup(x => x.Figure, x => x.Witness);

        static (Guid, string, DateOnly, DateOnly) PeriodOf(RevenueFiling filing) =>
            (filing.IssuerId, filing.Unit, filing.Start, filing.End);
    }

    /// <summary>
    /// <paramref name="totals"/> with the figures of <paramref name="readings"/> that are a total in
    /// their own right. A figure the filing's income statement contradicts never is, whatever else
    /// supports it. Otherwise it is one where the statement marks it as the total, where the filing's
    /// sums come to it and to no other figure, or, in the latest reading alone, where one of
    /// <paramref name="restatements"/> names it.
    /// </summary>
    public static ComparableRevenueTotals Weigh(
        RevenueTotals totals,
        IEnumerable<IGrouping<RevenueFiling, FinancialFact>> readings,
        ILookup<RevenueFigure, RevenueFiling> restatements,
        IReadOnlyCollection<FinancialFact> evidence,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById,
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> statements,
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)> sharedFilings = null
    )
    {
        var evidenceByFiling = Filings(evidence).ToLookup(g => g.Key);
        var standing = new HashSet<RevenueFigure>();
        var restated = new HashSet<RevenueFigure>();
        foreach (var filing in readings)
        {
            var values = filing.Select(f => f.Value).ToHashSet();
            var implied = Implied(
                Operands(evidenceByFiling[filing.Key].SelectMany(g => g), conceptsById),
                values
            )
                .Values.Distinct()
                .ToList();
            foreach (var (tag, value) in OneFigureTags(filing))
            {
                var figure = new RevenueFigure(filing.Key, tag);
                var answer = Ask(filing.Key, value, statements, sharedFilings);
                if (answer == StatementAnswer.Refused)
                    continue;
                if (answer == StatementAnswer.Confirmed || (implied is [var sum] && sum == value))
                    standing.Add(figure);
                else if (
                    restatements[figure]
                        .Any(witness =>
                            Ask(witness, value, statements, sharedFilings)
                            != StatementAnswer.Refused
                        )
                )
                    restated.Add(figure);
            }
        }
        return new ComparableRevenueTotals(totals.Claims, standing, restated);
    }

    // The tags of one filing and period with their figure; a tag stated at two figures names none.
    private static Dictionary<Guid, decimal> OneFigureTags(
        IGrouping<RevenueFiling, FinancialFact> filing
    ) =>
        filing
            .GroupBy(f => f.FinancialConceptId, f => f.Value)
            .Where(tag => tag.Distinct().Count() == 1)
            .ToDictionary(tag => tag.Key, tag => tag.First());

    private enum StatementAnswer
    {
        Silent,
        Confirmed,
        Refused,
    }

    private static StatementAnswer Ask(
        RevenueFiling filing,
        decimal total,
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> statements,
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)> sharedFilings
    )
    {
        var answer = StatementAnswer.Silent;
        foreach (
            var one in statements[(filing.IssuerId, filing.AccessionNumber)]
                .Select(statement => Ask(filing, total, statement))
        )
        {
            if (one == StatementAnswer.Refused)
                return one;
            if (one == StatementAnswer.Confirmed)
                answer = one;
        }
        // A shared filing's figures can add up under the wrong registrant. Its own statement
        // must confirm the total before arithmetic or a later filing can settle it.
        return
            answer == StatementAnswer.Silent
            && sharedFilings?.Contains((filing.IssuerId, filing.AccessionNumber)) == true
            ? StatementAnswer.Refused
            : answer;
    }

    // The statement's one total confirms the figure or refuses it: its only revenue figure, or the only
    // one of several it marks as a total. Two marked totals are two measures, and refuse it.
    // The same figure rounded is no other total: it neither confirms nor refuses.
    private static StatementAnswer Ask(
        RevenueFiling filing,
        decimal total,
        ReportedStatementPayload statement
    )
    {
        if (
            OffStatementFigures.ColumnFor(statement, filing.Start, filing.End) is not { } index
            || statement.Columns[index] is not { Scale: { } scale and > 0 } column
            || column.Currency != filing.Unit
        )
            return StatementAnswer.Silent;

        var rows = statement
            .Rows.Where(row =>
                !row.IsAbstract
                && row.PresentationContext == null
                && index < row.Values.Count
                && row.Values[index] != null
                && FilerStatementLines.ConceptOf(row) is { } concept
                && RankOf((concept.Taxonomy, concept.Tag)) >= 0
            )
            .Select(row => (Value: row.Values[index].Value * scale, row.IsTotal))
            .ToList();
        if (rows.Count == 0)
            return StatementAnswer.Silent;
        var figures = rows.Any(row => row.IsTotal) ? rows.Where(row => row.IsTotal) : rows;
        var stated = figures.Select(row => row.Value).Distinct().ToList();
        if (stated.Count == 1)
            return stated[0] == total ? StatementAnswer.Confirmed
                : total != 0 && GrossProfitMistag.SameFigure(stated[0], total)
                    ? StatementAnswer.Silent
                : StatementAnswer.Refused;
        return rows.Any(row => row.IsTotal) || !stated.Contains(total)
            ? StatementAnswer.Refused
            : StatementAnswer.Silent;
    }

    /// <summary>
    /// The claims that make no shown figure disappear, whichever reader works its quarters out. A
    /// quarter no filing states is one tag's longer figure less its shorter ones, so a part that leaves
    /// one of them takes the quarter with it, and a period whose tag also states a shorter one ending the
    /// same day can start showing the other. Each period the part's tag states is therefore corrected
    /// with everything the tag states inside it, or not at all: every filing there proves the same
    /// total's tag or states that tag at the same figure, and where a quarter is worked out, no filing
    /// states the total's tag at a second figure, since a quarter is never worked out across a restatement.
    /// </summary>
    private static List<RevenueTotalClaim> Hold(
        IReadOnlyCollection<RevenueTotalClaim> claims,
        IEnumerable<IGrouping<RevenueFiling, FinancialFact>> filings
    )
    {
        var kept = claims.ToDictionary(claim => claim.Filing);
        var issuers = claims.Select(claim => claim.Filing.IssuerId).ToHashSet();
        var byTag = filings
            .Where(filing => issuers.Contains(filing.Key.IssuerId))
            .SelectMany(filing => filing.Select(fact => new Statement(filing, fact)))
            .ToLookup(s => (s.Filing.Key.IssuerId, s.Filing.Key.Unit, s.Fact.FinancialConceptId));
        // Holding one period can break another, so the rule runs until a pass holds nothing. It only
        // removes, so the loop ends. An endless loop that returns from inside is valid here, but the test
        // run's coverage tool rewrites its Release build into a program the runtime rejects.
        for (var held = Held(); held.Count > 0; held = Held())
            foreach (var filing in held)
                kept.Remove(filing);
        return [.. kept.Values];

        HashSet<RevenueFiling> Held() =>
            kept
                .Values.SelectMany(claim =>
                    claim.PartConceptIds.Select(tag =>
                        (claim.Filing.IssuerId, claim.Filing.Unit, Tag: tag)
                    )
                )
                .Distinct()
                .SelectMany(part =>
                    byTag[part]
                        .Select(s => (s.Filing.Key.Start, s.Filing.Key.End))
                        .Distinct()
                        .SelectMany(period => Broken(part, period.Start, period.End))
                )
                .ToHashSet();

        // The claims to hold inside one period the part's tag states, none when it is corrected whole.
        List<RevenueFiling> Broken(
            (Guid IssuerId, string Unit, Guid Tag) part,
            DateOnly start,
            DateOnly end
        )
        {
            var used = PeriodsUsed(
                byTag[part].Select(s => (s.Filing.Key.Start, s.Filing.Key.End)).ToHashSet(),
                (start, end)
            );
            var inside = byTag[part]
                .Where(s => used.Periods.Contains((s.Filing.Key.Start, s.Filing.Key.End)))
                .ToList();
            var corrected = inside
                .Select(s => kept.GetValueOrDefault(s.Filing.Key))
                .Where(claim => claim?.PartConceptIds.Contains(part.Tag) == true)
                .ToList();
            if (corrected.Count == 0)
                return [];

            var total = corrected[0].TotalConceptId;
            var whole =
                corrected.All(claim => claim.TotalConceptId == total)
                && inside.All(s =>
                    kept.TryGetValue(s.Filing.Key, out var claim)
                        && claim.PartConceptIds.Contains(part.Tag)
                    || s.Filing.Any(other =>
                        other.FinancialConceptId == total && other.Value == s.Fact.Value
                    )
                )
                && (
                    !used.WorksOutAQuarter
                    || byTag[(part.IssuerId, part.Unit, total)]
                        .Where(s => used.Periods.Contains((s.Filing.Key.Start, s.Filing.Key.End)))
                        .GroupBy(s => (s.Filing.Key.Start, s.Filing.Key.End))
                        .All(period => period.Select(s => s.Fact.Value).Distinct().Count() == 1)
                );
            return whole ? [] : [.. corrected.Select(claim => claim.Filing)];
        }
    }

    // The periods of one tag that have to be read alike with the given one. A period with no quarter of
    // its own at its end leaves that quarter to work out: from a shorter period of the same start or, in
    // a year, from everything inside it. A quarter shares its end with the shorter periods inside it.
    private static (
        HashSet<(DateOnly Start, DateOnly End)> Periods,
        bool WorksOutAQuarter
    ) PeriodsUsed(
        IReadOnlyCollection<(DateOnly Start, DateOnly End)> stated,
        (DateOnly Start, DateOnly End) period
    )
    {
        var days = Days(period.Start, period.End);
        var inside = stated.Where(p => p.Start >= period.Start && p.End <= period.End).ToHashSet();
        if (days <= FiscalPeriodSpanDays.MaxQuarter)
            return (inside, false);
        if (inside.Any(p => p.End == period.End && IsQuarter(Days(p.Start, p.End))))
            return ([], false);

        var shorter = inside
            .Where(p => p.Start == period.Start && IsQuarter(Days(p.End, period.End) - 1))
            .ToList();
        if (days < FiscalPeriodSpanDays.MinAnnual)
            return shorter.Count > 0 ? ([period, .. shorter], true) : ([], false);
        return shorter.Count > 0 || inside.Count(p => IsQuarter(Days(p.Start, p.End))) >= 3
            ? (inside, true)
            : ([], false);
    }

    private static bool IsQuarter(int days) =>
        days is >= FiscalPeriodSpanDays.MinQuarter and <= FiscalPeriodSpanDays.MaxQuarter;

    private static int Days(DateOnly start, DateOnly end) => end.DayNumber - start.DayNumber;

    private sealed record Statement(
        IGrouping<RevenueFiling, FinancialFact> Filing,
        FinancialFact Fact
    );

    private static int RankOf((FactTaxonomy Taxonomy, string Tag) concept)
    {
        for (var rank = 0; rank < RevenueConcepts.Count; rank++)
            if (
                RevenueConcepts[rank].Taxonomy == concept.Taxonomy
                && RevenueConcepts[rank].Tag == concept.Tag
            )
                return rank;
        return -1;
    }

    // RevenueSlices keys its evidence by tag, dates and unit, not by issuer, so each issuer is judged on
    // its own figures; the order makes the verdict the same however the rows were read.
    private static List<FinancialFact> WithoutSlices(IEnumerable<FinancialFact> revenue) =>
        revenue
            .GroupBy(f => f.EquityIssuerId)
            .SelectMany(own =>
                RevenueSlices.Without([
                    .. own.OrderBy(f => f.FiledDate)
                        .ThenBy(f => f.AccessionNumber, StringComparer.Ordinal)
                        .ThenBy(f => f.Id),
                ])
            )
            .ToList();

    private static bool HoldsTwoFigures(IGrouping<RevenueFiling, FinancialFact> filing) =>
        filing.Select(f => f.Value).Distinct().Take(2).Count() == 2;

    private static IEnumerable<IGrouping<RevenueFiling, FinancialFact>> Filings(
        IEnumerable<FinancialFact> facts
    ) =>
        facts
            .Select(f => (Fact: f, Judged: RevenueFiling.TryOf(f, out var filing), Filing: filing))
            .Where(x => x.Judged)
            .GroupBy(x => x.Filing, x => x.Fact);
}
