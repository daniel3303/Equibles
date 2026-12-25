using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using ConceptRef = Equibles.Sec.FinancialFacts.Data.Statements.FinancialConceptAliases.ConceptRef;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Finds the filings that state a part of revenue under the revenue alias's first-ranked tag beside
/// the total under a later one, which the alias would read as the company's revenue (NetApp fiscal
/// 2026: Revenues 6,237M beside 6,925M of contract revenue, whose cost of 2,026M leaves the stated
/// gross profit of 4,899M). The filing's own figures for the exact period prove the total: revenue
/// less the costs it states is the income it states, to the unit. Nothing is computed for display, and
/// a total never carries to another period. Each period is judged by itself: one that no filing proves
/// takes nothing from the periods beside it (<see cref="Weigh"/>).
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
    /// The claims their filings' own income statements leave standing. <paramref name="statements"/> are
    /// the income statements of the claims' filings.
    /// </summary>
    public static RevenueTotals Settle(
        IReadOnlyCollection<RevenueTotalClaim> claims,
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> statements
    ) =>
        new(
            claims.Where(claim =>
                Ask(claim.Filing, claim.Total, statements) switch
                {
                    StatementAnswer.Refused => false,
                    StatementAnswer.Confirmed => true,
                    _ => !claim.NeedsStatement,
                }
            )
        );

    /// <summary>
    /// The filings and periods <see cref="Weigh"/> has to judge, those <paramref name="totals"/> corrects
    /// left out: every other figure of a proven period under a part's tag, and every figure of the shorter
    /// periods of a proven year. For a reader that compares figures (<paramref name="forComparison"/>)
    /// also every other period that states a part's tag, since the tag can be the total there.
    /// </summary>
    public static List<IGrouping<RevenueFiling, FinancialFact>> Readings(
        RevenueTotals totals,
        IReadOnlyCollection<FinancialFact> revenue,
        bool forComparison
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
        var proven = LatestProven(totals, revenue);
        return Filings(WithoutSlices(revenue))
            .Where(filing =>
                !corrected.Contains(filing.Key)
                && (
                    (forComparison || proven.ContainsKey(filing.Key.Period))
                        && filing.Any(f =>
                            parts.Contains((f.EquityIssuerId, f.Unit, f.FinancialConceptId))
                        )
                    || PartsOfTheYearAround(filing.Key.Period, proven).Count > 0
                )
            )
            .ToList();
    }

    /// <summary>
    /// <paramref name="totals"/> with what <paramref name="readings"/> show about the figures under a
    /// part's tag that their own filings do not correct.
    /// <list type="bullet">
    /// <item>A figure is a total in its own right where its filing's income statement marks it as one, or
    /// the filing's sums come to it and to no other figure. The total's tag in another filing is no proof:
    /// a filer can tag a part there too.</item>
    /// <item>Any other figure gives its place to the total of the latest filing that proves the period; a
    /// year takes an annual report.</item>
    /// <item>Inside a proven year, a part's figure for a period no filing proves is withheld where a
    /// filing that states it adds up to another figure and none adds up to it. What else that filing
    /// states for the period goes with it, unless its sums come to that. Any other figure stays.</item>
    /// </list>
    /// </summary>
    public static ComparableRevenueTotals Weigh(
        RevenueTotals totals,
        IReadOnlyCollection<IGrouping<RevenueFiling, FinancialFact>> readings,
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> evidence,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById,
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> statements
    )
    {
        var evidenceByFiling = Filings(evidence).ToLookup(g => g.Key);
        var standing = new HashSet<RevenueFigure>();
        var contradicted = new HashSet<RevenueFigure>();
        foreach (var filing in readings)
        {
            var implied = Implied(
                Operands(evidenceByFiling[filing.Key].SelectMany(g => g), conceptsById),
                filing.Select(f => f.Value).ToHashSet()
            );
            foreach (var (tag, value) in OneFigureTags(filing))
            {
                var figure = new RevenueFigure(filing.Key, tag);
                var answer = Ask(filing.Key, value, statements);
                if (
                    answer == StatementAnswer.Confirmed
                    || answer == StatementAnswer.Silent
                        && implied.Count > 0
                        && implied.Values.All(sum => sum == value)
                )
                    standing.Add(figure);
                else if (Contradicts(implied, value))
                    contradicted.Add(figure);
            }
        }

        var proven = LatestProven(totals, revenue);
        return new ComparableRevenueTotals(
            totals.Claims,
            standing,
            Replaced(readings, proven, standing),
            Withheld(readings, proven, standing, contradicted)
        );
    }

    // A gross profit that comes to less than the figure can leave out what other revenue costs.
    private static bool Contradicts(Dictionary<RevenueIdentities, decimal> implied, decimal value)
    {
        var sums = implied
            .Where(sum => sum.Key != RevenueIdentities.GrossProfit || sum.Value > value)
            .ToList();
        return sums.Count > 0
            && !implied.Values.Any(sum => GrossProfitMistag.SameFigure(sum, value));
    }

    // The latest proven total of each period, with the fact that states it.
    private static Dictionary<
        RevenuePeriod,
        (RevenueTotalClaim Claim, FinancialFact Total)
    > LatestProven(RevenueTotals totals, IReadOnlyCollection<FinancialFact> revenue)
    {
        var claims = totals.Claims.ToDictionary(claim => claim.Filing);
        return revenue
            .Select(f =>
                (
                    Claim: RevenueFiling.TryOf(f, out var filing)
                        ? claims.GetValueOrDefault(filing)
                        : null,
                    Total: f
                )
            )
            .Where(x =>
                x.Claim is { } claim
                && claim.TotalConceptId == x.Total.FinancialConceptId
                && claim.Total == x.Total.Value
                && (
                    !IsYear(claim.Filing.Period)
                    || FinancialFactSourcePriority.IsAnnualPeriodicForm(x.Total.Form)
                )
            )
            .GroupBy(x => x.Claim.Filing.Period)
            .ToDictionary(
                period => period.Key,
                period =>
                    period
                        .OrderByDescending(x => x.Total.FiledDate)
                        .ThenByDescending(x => x.Total.AccessionNumber, StringComparer.Ordinal)
                        .First()
            );
    }

    private static Dictionary<RevenueFigure, (Guid Place, FinancialFact Total)> Replaced(
        IEnumerable<IGrouping<RevenueFiling, FinancialFact>> readings,
        Dictionary<RevenuePeriod, (RevenueTotalClaim Claim, FinancialFact Total)> proven,
        HashSet<RevenueFigure> standing
    ) =>
        readings
            .Where(filing => proven.ContainsKey(filing.Key.Period))
            .SelectMany(filing =>
                filing
                    .Select(f => new RevenueFigure(filing.Key, f.FinancialConceptId))
                    .Distinct()
                    .Where(figure =>
                        proven[filing.Key.Period].Claim.PartConceptIds.Contains(figure.ConceptId)
                        && !standing.Contains(figure)
                    )
            )
            .ToDictionary(
                figure => figure,
                figure =>
                {
                    var (claim, total) = proven[figure.Filing.Period];
                    return (claim.PlaceConceptId, total);
                }
            );

    private static HashSet<RevenueFigure> Withheld(
        IEnumerable<IGrouping<RevenueFiling, FinancialFact>> readings,
        Dictionary<RevenuePeriod, (RevenueTotalClaim Claim, FinancialFact Total)> proven,
        HashSet<RevenueFigure> standing,
        HashSet<RevenueFigure> contradicted
    )
    {
        var withheld = new HashSet<RevenueFigure>();
        var inside = readings
            .Where(filing => !proven.ContainsKey(filing.Key.Period))
            .Select(filing =>
                (Filing: filing, Parts: PartsOfTheYearAround(filing.Key.Period, proven))
            )
            .Where(x => x.Parts.Count > 0)
            .ToList();
        foreach (var period in inside.GroupBy(x => x.Filing.Key.Period))
        {
            var figures = period
                .SelectMany(x =>
                    x.Filing.Select(f =>
                        (
                            Figure: new RevenueFigure(x.Filing.Key, f.FinancialConceptId),
                            f.Value,
                            IsPart: x.Parts.Contains(f.FinancialConceptId)
                        )
                    )
                )
                .ToList();
            var right = figures
                .Where(x => standing.Contains(x.Figure))
                .Select(x => x.Value)
                .ToHashSet();
            var wrong = figures
                .Where(x => x.IsPart && contradicted.Contains(x.Figure) && !right.Contains(x.Value))
                .Select(x => (x.Figure.ConceptId, x.Value))
                .ToHashSet();
            var filings = figures
                .Where(x => wrong.Contains((x.Figure.ConceptId, x.Value)))
                .Select(x => x.Figure.Filing)
                .ToHashSet();
            withheld.UnionWith(
                figures
                    .Where(x => filings.Contains(x.Figure.Filing) && !right.Contains(x.Value))
                    .Select(x => x.Figure)
            );
        }

        // A longer figure of the same tag and end would work the withheld quarter out again.
        var ends = withheld
            .Where(figure => figure.Filing.Days <= FiscalPeriodSpanDays.MaxQuarter)
            .Select(figure => (figure.Filing.IssuerId, figure.Filing.Unit, figure.Filing.End))
            .ToHashSet();
        withheld.UnionWith(
            inside
                .Where(x =>
                    ends.Contains((x.Filing.Key.IssuerId, x.Filing.Key.Unit, x.Filing.Key.End))
                )
                .SelectMany(x =>
                    x.Filing.Select(f => new RevenueFigure(x.Filing.Key, f.FinancialConceptId))
                        .Where(figure =>
                            x.Parts.Contains(figure.ConceptId) && !standing.Contains(figure)
                        )
                )
        );
        return withheld;
    }

    // The tags that name a part in the proven years a shorter period lies in, none for a year.
    private static HashSet<Guid> PartsOfTheYearAround(
        RevenuePeriod period,
        Dictionary<RevenuePeriod, (RevenueTotalClaim Claim, FinancialFact Total)> proven
    ) =>
        IsYear(period)
            ? []
            : proven
                .Where(year =>
                    IsYear(year.Key)
                    && year.Key.IssuerId == period.IssuerId
                    && year.Key.Unit == period.Unit
                    && year.Key.Start <= period.Start
                    && year.Key.End >= period.End
                )
                .SelectMany(year => year.Value.Claim.PartConceptIds)
                .ToHashSet();

    private static bool IsYear(RevenuePeriod period) =>
        period.Days >= FiscalPeriodSpanDays.MinAnnual;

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
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> statements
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
        return answer;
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
