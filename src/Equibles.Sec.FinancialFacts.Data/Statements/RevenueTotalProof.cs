using Equibles.Sec.Data.Models;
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
    internal const string NetOfInterestExpense = "RevenuesNetOfInterestExpense";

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
    /// The filings to judge: those of <paramref name="revenue"/> that state more than one revenue figure
    /// for a period, and every other filing of the same period, which can prove or restate the one figure
    /// it states. The slices <see cref="RevenueSlices"/> drops are no candidates.
    /// </summary>
    public static List<IGrouping<RevenueFiling, FinancialFact>> Competing(
        IReadOnlyCollection<FinancialFact> revenue
    )
    {
        var filings = Filings(WithoutSlices(revenue)).ToList();
        var periods = filings
            .Where(HoldsTwoFigures)
            .Select(filing => filing.Key.Period)
            .ToHashSet();
        return filings.Where(filing => periods.Contains(filing.Key.Period)).ToList();
    }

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
            .GroupBy(filing => filing.Key.Period)
            .SelectMany(period =>
            {
                var rivals = period
                    .Where(HoldsTwoFigures)
                    .SelectMany(filing => Candidates(filing, conceptsById))
                    .ToList();
                var claims = period
                    .Select(filing =>
                    {
                        var figures = evidenceByFiling.GetValueOrDefault(filing.Key) ?? [];
                        return HoldsTwoFigures(filing)
                            ? Claim(filing, figures, conceptsById)
                            : OneFigureClaim(filing, rivals, figures, conceptsById);
                    })
                    .OfType<RevenueTotalClaim>()
                    .ToList();
                // Without a part to correct, no statement needs to be read.
                return claims.Any(claim => claim.PartConceptIds.Count > 0) ? claims : [];
            })
            .ToList();
    }

    private static List<(FinancialFact Fact, int Rank)> Candidates(
        IEnumerable<FinancialFact> filing,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById
    ) =>
        filing
            .Where(f => conceptsById.ContainsKey(f.FinancialConceptId))
            .Select(f => (Fact: f, Rank: RankOf(conceptsById[f.FinancialConceptId])))
            .Where(c => c.Rank >= 0)
            .OrderBy(c => c.Rank)
            .ThenBy(c => c.Fact.Value)
            .ToList();

    // The one figure a filing states for a period where another filing states two. Its parts are the
    // tags those rank above it with another figure, unless filed since: a later figure can restate the
    // period, not state a part of it. Without a part it corrects nothing by itself, and
    // counts only as a later version of a total another filing proves (Settle).
    private static RevenueTotalClaim OneFigureClaim(
        IGrouping<RevenueFiling, FinancialFact> filing,
        List<(FinancialFact Fact, int Rank)> rivals,
        IReadOnlyCollection<FinancialFact> figures,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById
    )
    {
        var operands = Operands(figures, conceptsById);
        if (HoldsBankComponents(operands) || Candidates(filing, conceptsById) is not [var own, ..])
            return null;

        var total = own.Fact.Value;
        var implied = Implied(operands, new HashSet<decimal> { total });
        var identities = IdentitiesOf(implied, total);
        // The one tag a statement carries can name a line above its total: contract revenue of 101 where
        // the filing's own sums come to 89. The statement alone proves only what no sum speaks against.
        if (identities == RevenueIdentities.None && Contradicts(implied, operands, total))
            return null;
        var parts = rivals
            .Where(c =>
                c.Rank < own.Rank
                && c.Fact.FiledDate <= own.Fact.FiledDate
                && !GrossProfitMistag.SameFigure(c.Fact.Value, total)
            )
            .ToList();
        // A larger figure can hold revenue whose costs the gross profit leaves out, or that the statement
        // shows on another line, as can the costs beside one income.
        var lowers = parts.Any(c => c.Fact.Value > total);
        if (
            lowers
                && (
                    identities is RevenueIdentities.None or RevenueIdentities.GrossProfit
                    || RestsOnOneIncome(identities)
                )
            || lowers && IsNetOfInterest(own.Fact, conceptsById)
            || parts.Any(c => IsNetOfInterest(c.Fact, conceptsById))
        )
            return null;
        return new RevenueTotalClaim(
            filing.Key,
            parts.Count > 0 ? parts[0].Fact.FinancialConceptId : own.Fact.FinancialConceptId,
            parts.Select(c => c.Fact.FinancialConceptId).ToHashSet(),
            own.Fact.FinancialConceptId,
            parts.Count > 0 ? parts[0].Fact.Value : total,
            total,
            identities,
            NeedsStatement: implied.Count == 0 || implied.Values.Any(value => value != total)
        );
    }

    // The bank rule sums these two wherever one filing states both.
    private static bool HoldsBankComponents(ILookup<Operand, decimal> operands) =>
        operands.Contains(Operand.NetInterestIncome)
        && operands.Contains(Operand.NoninterestIncome);

    private static RevenueIdentities IdentitiesOf(
        Dictionary<RevenueIdentities, decimal> implied,
        decimal total
    ) =>
        implied
            .Where(i => i.Value == total)
            .Aggregate(RevenueIdentities.None, (all, i) => all | i.Key);

    private static RevenueTotalClaim Claim(
        IGrouping<RevenueFiling, FinancialFact> filing,
        IReadOnlyCollection<FinancialFact> figures,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById
    )
    {
        var operands = Operands(figures, conceptsById);
        if (HoldsBankComponents(operands))
            return null;

        var candidates = Candidates(filing, conceptsById);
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

        var identities = IdentitiesOf(implied, total);
        if (total < part && identities == RevenueIdentities.GrossProfit)
            return null;
        var winner = candidates.First(c => c.Fact.Value == total);
        // A tag the filing states at two figures names neither of them as the total.
        if (candidates.Any(c => c.Rank == winner.Rank && c.Fact.Value != total))
            return null;
        var parts = candidates.Where(c => c.Rank < winner.Rank).ToList();
        if (
            parts.Any(c => IsNetOfInterest(c.Fact, conceptsById))
            || (
                total < part
                && candidates.Any(c =>
                    c.Fact.Value == total && IsNetOfInterest(c.Fact, conceptsById)
                )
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
            contradicting.Count > 0 || RestsOnOneIncome(identities)
        );
    }

    private static bool RestsOnOneIncome(RevenueIdentities identities) =>
        identities
            is RevenueIdentities.CostsAndExpenses
                or RevenueIdentities.PretaxIncome
                or RevenueIdentities.OperatingExpensesAlone;

    private static bool IsNetOfInterest(
        FinancialFact fact,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById
    ) => conceptsById[fact.FinancialConceptId].Tag == NetOfInterestExpense;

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
    /// Two revenue figures can be totals on different tax bases. Require the smaller amount
    /// inside a complete breakdown of the larger one on the same column and scale.
    /// </summary>
    public static bool ShowsBreakdown(
        ReportedStatementPayload statement,
        RevenueTotalClaim claim,
        (FactTaxonomy Taxonomy, string Tag) total
    )
    {
        var filing = claim.Filing;
        if (
            OffStatementFigures.ColumnFor(statement, filing.Start, filing.End) is not { } index
            || statement.Columns[index] is not { IsInstant: false, Scale: > 0 } column
            || column.Currency != filing.Unit
            || HeadlineRevenue.Find(statement) is not { } line
            || FilerStatementLines.ConceptOf(line) is not { } concept
            || (concept.Taxonomy, concept.Tag) != total
            || index >= line.Values.Count
            || line.Values[index] * column.Scale != claim.Total
        )
            return false;

        var members = statement
            .Rows.Where(row =>
                !row.IsAbstract
                && row.Taxonomy == line.Taxonomy
                && row.Concept == line.Concept
                && row.PresentationContext != null
            )
            .Select(row => (Row: row, Parts: row.PresentationContext.Split('=')))
            .Where(m => m.Parts is [not "", not ""])
            .GroupBy(m => m.Parts[0]);
        return members.Any(axis =>
            axis.Count() > 1
            && axis.DistinctBy(m => m.Parts[1]).Count() == axis.Count()
            && axis.All(m => index < m.Row.Values.Count && m.Row.Values[index] != null)
            && axis.Any(m => m.Row.Values[index] * column.Scale == claim.Part)
            && axis.Sum(m => m.Row.Values[index]) * column.Scale == claim.Total
        );
    }

    /// <summary>
    /// The claims their filings' own income statements leave standing. A filing that states one figure
    /// counts only where a filing of the period states a part beside the total. <paramref name="statements"/>
    /// are the income statements of the claims' filings.
    /// </summary>
    public static RevenueTotals Settle(
        IReadOnlyCollection<RevenueTotalClaim> claims,
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> statements,
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)> sharedFilings = null
    )
    {
        var standing = claims
            .Where(claim =>
                Ask(claim.Filing, claim.Total, statements, sharedFilings) switch
                {
                    StatementAnswer.Refused => false,
                    StatementAnswer.Confirmed => true,
                    _ => !claim.NeedsStatement,
                }
            )
            .ToList();
        var corrected = standing
            .Where(claim => claim.PartConceptIds.Count > 0)
            .Select(claim => claim.Filing.Period)
            .ToHashSet();
        return new(standing.Where(claim => corrected.Contains(claim.Filing.Period)));
    }

    /// <summary>
    /// The filings and periods <see cref="Weigh"/> has to judge, those that prove a total themselves left
    /// out: every other filing that states a part's tag for a proven period, and every filing of the
    /// shorter periods of a proven year. For a reader that compares figures
    /// (<paramref name="forComparison"/>) every other filing, since any figure can be set against a total.
    /// </summary>
    public static List<IGrouping<RevenueFiling, FinancialFact>> Readings(
        RevenueTotals totals,
        IReadOnlyCollection<FinancialFact> revenue,
        bool forComparison
    )
    {
        var proving = totals.Claims.Select(claim => claim.Filing).ToHashSet();
        var proven = LatestProven(totals, revenue);
        return Filings(WithoutSlices(revenue))
            .Where(filing =>
                !proving.Contains(filing.Key)
                && (
                    forComparison
                    || proven.TryGetValue(filing.Key.Period, out var period)
                        && filing.Any(f => period.PartConceptIds.Contains(f.FinancialConceptId))
                    || PartsOfTheYearAround(filing.Key.Period, proven).Count > 0
                )
            )
            .ToList();
    }

    /// <summary>
    /// The filings of <paramref name="readings"/> whose income statement can change what
    /// <see cref="Weigh"/> finds: those that decide what is shown, those on a part's tag, and those whose
    /// own sums do not prove every figure they state, since only the statement can prove the rest. The sums
    /// of <paramref name="sharedFilings"/> prove nothing without it.
    /// </summary>
    public static List<RevenueFiling> StatementsToAsk(
        RevenueTotals totals,
        IReadOnlyCollection<IGrouping<RevenueFiling, FinancialFact>> readings,
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> evidence,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById,
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)> sharedFilings = null
    )
    {
        var shown = Readings(totals, revenue, forComparison: false)
            .Select(filing => filing.Key)
            .ToHashSet();
        var parts = totals
            .Claims.SelectMany(claim =>
                claim.PartConceptIds.Select(id => (claim.Filing.IssuerId, claim.Filing.Unit, id))
            )
            .ToHashSet();
        var evidenceByFiling = Filings(evidence).ToLookup(g => g.Key);
        return readings
            .Where(filing =>
                shown.Contains(filing.Key)
                || filing.Any(f =>
                    parts.Contains((filing.Key.IssuerId, filing.Key.Unit, f.FinancialConceptId))
                )
                || sharedFilings?.Contains((filing.Key.IssuerId, filing.Key.AccessionNumber))
                    == true
                || !SumsProveEveryFigure(filing)
            )
            .Select(filing => filing.Key)
            .ToList();

        bool SumsProveEveryFigure(IGrouping<RevenueFiling, FinancialFact> filing)
        {
            var sums = Implied(
                Operands(evidenceByFiling[filing.Key].SelectMany(g => g), conceptsById),
                filing.Select(f => f.Value).ToHashSet()
            ).Values;
            return sums.Count > 0 && sums.All(sum => filing.All(f => f.Value == sum));
        }
    }

    /// <summary>
    /// <paramref name="totals"/> with what <paramref name="readings"/> show about the figures their own
    /// filings do not prove.
    /// <list type="bullet">
    /// <item>A figure is proven where its filing's income statement marks it as the total, or the filing's
    /// sums come to it and to no other figure. The total's tag in another filing is no proof: a filer can
    /// tag a part there too.</item>
    /// <item>The latest filing that proves a period decides it: an older figure gives its place to that
    /// total, and so does an unproven one under a part's tag in any filing. A year takes an annual report.</item>
    /// <item>Inside a proven year, a period no filing proves shows nothing once a filing that states a
    /// part's figure for it adds up to another figure, except a figure some filing of it proves.</item>
    /// <item>A figure its own filing does not prove is never set against a proven total.</item>
    /// </list>
    /// </summary>
    public static ComparableRevenueTotals Weigh(
        RevenueTotals totals,
        IReadOnlyCollection<IGrouping<RevenueFiling, FinancialFact>> readings,
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> evidence,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> conceptsById,
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> statements,
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)> sharedFilings = null,
        bool confirmUnchangedAmendments = false
    )
    {
        var evidenceByFiling = Filings(evidence).ToLookup(g => g.Key);
        var claims = totals.Claims.ToDictionary(claim => claim.Filing);
        var filings = Filings(WithoutSlices(revenue)).ToList();
        var standing = filings
            .SelectMany(filing => filing)
            .Where(f =>
                RevenueFiling.TryOf(f, out var filing)
                && claims.TryGetValue(filing, out var claim)
                && claim.Total == f.Value
            )
            .Select(FigureOf)
            .ToHashSet();
        var contradicted = new HashSet<RevenueFigure>();
        var repeated = new List<FinancialFact>();
        foreach (var filing in readings)
        {
            var operands = Operands(evidenceByFiling[filing.Key].SelectMany(g => g), conceptsById);
            var implied = Implied(operands, filing.Select(f => f.Value).ToHashSet());
            foreach (var (tag, value) in OneFigureTags(filing))
            {
                var figure = new RevenueFigure(filing.Key, tag);
                var answer = Ask(filing.Key, value, statements, sharedFilings);
                if (
                    answer == StatementAnswer.Confirmed
                    || answer == StatementAnswer.Silent
                        && implied.Count > 0
                        && implied.Values.All(sum => sum == value)
                )
                    standing.Add(figure);
                else if (Contradicts(implied, operands, value))
                    contradicted.Add(figure);
                else if (
                    confirmUnchangedAmendments
                    && answer == StatementAnswer.Silent
                    && implied.Count == 0
                    && filing.All(f => f.Form == DocumentType.TenQa && f.Value == value)
                    && filing.Any(f => f.FinancialConceptId != tag)
                )
                    repeated.Add(filing.First(f => f.FinancialConceptId == tag));
            }
        }

        // An amendment can repeat the quarter under both tags without repeating the costs.
        // It may support subtraction only if that exact tag has never changed and a prior
        // periodic filing independently proves the same amount. No filed row is replaced.
        if (repeated.Count > 0)
        {
            var versions = filings
                .SelectMany(g => g)
                .Where(f => FinancialFactSourcePriority.IsInterimPeriodicForm(f.Form))
                .ToLookup(f => (FigureOf(f).Filing.Period, f.FinancialConceptId));
            var confirmed = repeated
                .Where(f =>
                {
                    var history = versions[(FigureOf(f).Filing.Period, f.FinancialConceptId)];
                    return history.All(v => v.Value == f.Value)
                        && history.Any(v =>
                            v.FiledDate < f.FiledDate && standing.Contains(FigureOf(v))
                        );
                })
                .Select(FigureOf)
                .ToList();
            standing.UnionWith(confirmed);
        }

        var proven = LatestProven(totals, revenue);
        return new ComparableRevenueTotals(
            totals.Claims,
            standing,
            Replaced(filings, claims, proven, standing),
            Withheld(readings, proven, standing, contradicted)
        );
    }

    // A sum that leaves out a cost is no sign the figure is wrong: the gross profit can leave out what
    // other revenue costs, and "costs and expenses" can leave out the cost of revenue stated beside it.
    private static bool Contradicts(
        Dictionary<RevenueIdentities, decimal> implied,
        ILookup<Operand, decimal> operands,
        decimal value
    )
    {
        var costs = operands[Operand.CostOfRevenue]
            .Concat(operands[Operand.IfrsCostOfSales])
            .ToList();
        return implied.Any(sum => !LeavesOutACost(sum.Key, sum.Value))
            && !implied.Values.Any(sum => GrossProfitMistag.SameFigure(sum, value));

        bool LeavesOutACost(RevenueIdentities identity, decimal sum) =>
            identity switch
            {
                RevenueIdentities.GrossProfit => sum <= value,
                RevenueIdentities.CostOfRevenueAndOperatingExpenses => false,
                _ => costs.Any(cost => GrossProfitMistag.SameFigure(sum + cost, value)),
            };
    }

    // The latest proven total of one period: the claim and the fact that state it, every tag a claim of
    // the period names as a part, and the first of them, whose place the total takes.
    private sealed record ProvenPeriod(
        RevenueTotalClaim Claim,
        FinancialFact Total,
        IReadOnlySet<Guid> PartConceptIds,
        Guid PlaceConceptId
    );

    private static Dictionary<RevenuePeriod, ProvenPeriod> LatestProven(
        RevenueTotals totals,
        IReadOnlyCollection<FinancialFact> revenue
    )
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
            .Select(period =>
            {
                var versions = period
                    .OrderByDescending(x => x.Total.FiledDate)
                    .ThenByDescending(x => x.Total.AccessionNumber, StringComparer.Ordinal)
                    .ToList();
                // The same total rounded in a later report is no other version of it.
                var latest = versions.Find(x =>
                    x.Claim.PartConceptIds.Count > 0
                    && GrossProfitMistag.SameFigure(x.Total.Value, versions[0].Total.Value)
                );
                var (claim, total) = latest.Claim == null ? versions[0] : latest;
                return new ProvenPeriod(
                    claim,
                    total,
                    versions.SelectMany(x => x.Claim.PartConceptIds).ToHashSet(),
                    versions.MaxBy(x => x.Claim.PartConceptIds.Count).Claim.PlaceConceptId
                );
            })
            // A later report can prove a total no filing states a part beside any more.
            .Where(period => period.PartConceptIds.Count > 0)
            .ToDictionary(period => period.Claim.Filing.Period);
    }

    private static Dictionary<RevenueFigure, (Guid Place, FinancialFact Total)> Replaced(
        IEnumerable<IGrouping<RevenueFiling, FinancialFact>> filings,
        Dictionary<RevenueFiling, RevenueTotalClaim> claims,
        Dictionary<RevenuePeriod, ProvenPeriod> proven,
        HashSet<RevenueFigure> standing
    )
    {
        var replaced = new Dictionary<RevenueFigure, (Guid, FinancialFact)>();
        foreach (var filing in filings)
        {
            if (
                !proven.TryGetValue(filing.Key.Period, out var latest)
                || filing.Key == latest.Claim.Filing
                // A filing that proves the same total puts it in its part's place itself.
                || claims.TryGetValue(filing.Key, out var own)
                    && (own.Total == latest.Total.Value || !IsOlder(filing))
            )
                continue;
            foreach (var fact in filing)
            {
                var figure = FigureOf(fact);
                var isPart = latest.PartConceptIds.Contains(fact.FinancialConceptId);
                if (
                    isPart && !standing.Contains(figure)
                    || IsOlder(filing)
                        && !GrossProfitMistag.SameFigure(fact.Value, latest.Total.Value)
                )
                    replaced[figure] = (
                        isPart ? latest.PlaceConceptId : fact.FinancialConceptId,
                        latest.Total
                    );
            }

            bool IsOlder(IEnumerable<FinancialFact> facts) =>
                facts.First().FiledDate < latest.Total.FiledDate;
        }
        return replaced;
    }

    private static HashSet<RevenueFigure> Withheld(
        IEnumerable<IGrouping<RevenueFiling, FinancialFact>> readings,
        Dictionary<RevenuePeriod, ProvenPeriod> proven,
        HashSet<RevenueFigure> standing,
        HashSet<RevenueFigure> contradicted
    )
    {
        var figures = readings
            .Where(filing => !proven.ContainsKey(filing.Key.Period))
            .Select(filing =>
                (Filing: filing, Parts: PartsOfTheYearAround(filing.Key.Period, proven))
            )
            .Where(x => x.Parts.Count > 0)
            .SelectMany(x =>
                x.Filing.Select(f =>
                    (Figure: FigureOf(f), f.Value, IsPart: x.Parts.Contains(f.FinancialConceptId))
                )
            )
            .ToList();
        // A figure one filing proves is right in every other that states it for the period.
        var right = figures
            .Where(x => standing.Contains(x.Figure))
            .Select(x => (PeriodOf(x.Figure.Filing.Period), x.Value))
            .ToHashSet();
        var unproven = figures
            .Where(x => !right.Contains((PeriodOf(x.Figure.Filing.Period), x.Value)))
            .ToList();
        var blank = unproven
            .Where(x => x.IsPart && contradicted.Contains(x.Figure))
            .Select(x => x.Figure.Filing.Period)
            .ToHashSet();
        // Any other unproven figure that ends with a blank quarter would bring it back: a longer one by
        // subtraction, one dated a day off as the quarter itself.
        var ends = blank
            .Where(period => period.Days <= FiscalPeriodSpanDays.MaxQuarter)
            .Select(period => (period.IssuerId, period.Unit, period.End))
            .ToHashSet();
        return unproven
            .Where(x =>
                x.Figure.Filing.Period is var period
                && (
                    blank.Contains(period)
                    || ends.Contains((period.IssuerId, period.Unit, period.End))
                )
            )
            .Select(x => x.Figure)
            .ToHashSet();

        // Two spans of about a quarter with one end are one quarter.
        static (Guid, string, DateOnly?, DateOnly) PeriodOf(RevenuePeriod period) =>
            (
                period.IssuerId,
                period.Unit,
                period.Days <= FiscalPeriodSpanDays.MaxQuarter ? null : period.Start,
                period.End
            );
    }

    private static RevenueFigure FigureOf(FinancialFact fact) =>
        RevenueFiling.TryOf(fact, out var filing)
            ? new RevenueFigure(filing, fact.FinancialConceptId)
            : default;

    // The tags that name a part in the proven years a shorter period lies in, none for a year.
    private static HashSet<Guid> PartsOfTheYearAround(
        RevenuePeriod period,
        Dictionary<RevenuePeriod, ProvenPeriod> proven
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
                .SelectMany(year => year.Value.PartConceptIds)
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
