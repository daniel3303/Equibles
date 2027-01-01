using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The depreciation and amortization a us-gaap filing's own cash-flow statement adds back in exactly two lines, one of
/// each, with no total: the sum of the two is the period's charge. The notes may state less than the statement (AMD
/// FY2025: 521M plus 2,300M in the notes, 750M plus 2,254M on the statement), and a note may tag one line under a
/// total's concept (FIX FY2025: 62.4M under <c>DepreciationAndAmortization</c>, its depreciation alone, beside 79.6M of
/// amortization). A statement with any third line of depreciation or amortization gives nothing, since what it holds
/// is unknown.
/// </summary>
public static class PresentedDepreciationParts
{
    /// <summary>
    /// The concept id a sum carries into <see cref="DepreciationTotal.Fold"/>, which tells it from the sums of anchored
    /// lines by it and hands it out under <see cref="DepreciationTotal.ConceptId"/>.
    /// </summary>
    public static readonly Guid ConceptId = new("a94c2e6b-0f37-4d1a-8b52-e6d7139c40f8");

    private const string UsGaap = "us-gaap";
    private const string DepreciationTag = "Depreciation";

    /// <summary>The us-gaap tags of a depreciation line.</summary>
    public static IReadOnlyList<string> DepreciationTags { get; } =
    [DepreciationTag, "DepreciationNonproduction", "OtherDepreciationAndAmortization"];

    /// <summary>The us-gaap tags of an amortization line.</summary>
    public static IReadOnlyList<string> AmortizationTags { get; } =
    ["AmortizationOfIntangibleAssets", "AdjustmentForAmortization"];

    private static readonly Regex NamesCharge = new(
        "depreciat|amorti[sz]|depletion|accretion",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // Add-backs that amortize something other than property or intangible assets, by label and by us-gaap concept.
    private static readonly Regex NamesOtherCharge = new(
        "debt|financ|premium|discount|loan|stock|share|compensation|bond|securit|lease|right.of.use|\\brou\\b"
            + "|contract cost|commission|investment|note|issuance|warrant|swap|hedg|grant|deferred|unearned|royalt"
            + "|acquire contract|obtain|fulfil|customer acq",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );
    private static readonly Regex TagsOtherCharge = new(
        "Debt|Financing|Premium|Discount|Loan|Stock|ShareBased|Securit|Lease|Investment|DeferredCharges|ContractCost"
            + "|Accretion(?!Net)",
        RegexOptions.CultureInvariant
    );

    /// <summary>
    /// The sums of <paramref name="facts"/>, one issuer's consolidated facts of the two lines' tags, one per filing and
    /// exact period. <paramref name="totals"/> holds the issuer's facts of the alias, from any filing: a period one of
    /// them states a true total for gives no sum. A total equal to one of the two lines is that line again, never the
    /// total, but only beside a line tagged as depreciation alone. <paramref name="statementsOf"/> gives the cash-flow
    /// statements of an accession, with their scales.
    /// </summary>
    public static List<FinancialFact> Sums(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> totals,
        IReadOnlyDictionary<Guid, string> tagByConceptId,
        Func<string, IEnumerable<(ReportedStatementPayload Payload, long Scale)>> statementsOf
    )
    {
        var totalsByPeriod = totals.ToLookup(PeriodOf);
        return Candidates(facts, totals, tagByConceptId)
            .GroupBy(pair => (pair.Depreciation.AccessionNumber, PeriodOf(pair.Depreciation)))
            .Select(filing =>
            {
                var statements = statementsOf(filing.Key.AccessionNumber).ToList();
                return filing.FirstOrDefault(pair =>
                    statements.Any(statement =>
                        Presents(
                            statement.Payload,
                            statement.Scale,
                            pair,
                            tagByConceptId,
                            refusesTotals: totalsByPeriod[filing.Key.Item2].Any()
                        )
                    )
                );
            })
            .Where(pair => pair.Depreciation != null)
            .Select(pair => Sum(pair.Depreciation, pair.Amortization))
            .ToList();
    }

    /// <summary>
    /// The accessions whose statements <see cref="Sums"/> reads: those stating both parts of a period no filing states a
    /// true total for.
    /// </summary>
    public static List<string> AccessionsToRead(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> totals,
        IReadOnlyDictionary<Guid, string> tagByConceptId
    ) =>
        Candidates(facts, totals, tagByConceptId)
            .Select(pair => pair.Depreciation.AccessionNumber)
            .Distinct()
            .ToList();

    private static IEnumerable<(FinancialFact Depreciation, FinancialFact Amortization)> Candidates(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> totals,
        IReadOnlyDictionary<Guid, string> tagByConceptId
    )
    {
        string TagOf(FinancialFact fact) => tagByConceptId[fact.FinancialConceptId];
        var totalsByPeriod = totals.ToLookup(PeriodOf, f => f.Value);
        return from fact in facts
            where fact.Value > 0m && fact.AccessionNumber != null
            group fact by (fact.AccessionNumber, PeriodOf(fact)) into filing
            let stated = totalsByPeriod[filing.Key.Item2].ToList()
            from depreciation in filing.Where(f => DepreciationTags.Contains(TagOf(f)))
            from amortization in filing.Where(f => AmortizationTags.Contains(TagOf(f)))
            where
                stated.Count == 0
                || (
                    TagOf(depreciation) == DepreciationTag
                    && stated.All(total =>
                        IsSameFigure(total, depreciation.Value)
                        || IsSameFigure(total, amortization.Value)
                    )
                )
            select (depreciation, amortization);
    }

    // The statement's add-backs, in the column that shows the pair, are the pair and no other line of the charge.
    private static bool Presents(
        ReportedStatementPayload payload,
        long scale,
        (FinancialFact Depreciation, FinancialFact Amortization) pair,
        IReadOnlyDictionary<Guid, string> tagByConceptId,
        bool refusesTotals
    )
    {
        if (payload == null)
            return false;
        var end = payload.Rows.FindIndex(row =>
            row.Taxonomy == UsGaap
            && row.PresentationContext == null
            && row.Concept?.StartsWith(
                "NetCashProvidedByUsedInOperatingActivities",
                StringComparison.Ordinal
            ) == true
            && row.Values.Any(value => value != null)
        );
        if (end < 0)
            return false;
        var addBacks = payload.Rows.Take(end).ToList();
        if (refusesTotals && addBacks.Any(IsStatedTotal))
            return false;
        for (var i = 0; i < payload.Columns.Count; i++)
        {
            var column = payload.Columns[i];
            if (column.PeriodEnd != pair.Depreciation.PeriodEnd)
                continue;
            var unit = column.Scale ?? scale;
            var charges = addBacks.Where(row => IsChargeLine(row, i)).ToList();
            if (
                charges.Count == 2
                && charges.Any(row => Shows(row, i, unit, pair.Depreciation, tagByConceptId))
                && charges.Any(row => Shows(row, i, unit, pair.Amortization, tagByConceptId))
            )
                return true;
        }
        return false;
    }

    private static bool Shows(
        ReportedStatementRow row,
        int column,
        long unit,
        FinancialFact fact,
        IReadOnlyDictionary<Guid, string> tagByConceptId
    ) =>
        row.Taxonomy == UsGaap
        && row.Concept == tagByConceptId[fact.FinancialConceptId]
        && row.Values[column] is { } shown
        && Math.Abs(shown * unit - fact.Value) * 2 <= unit;

    private static bool IsStatedTotal(ReportedStatementRow row) =>
        row.Taxonomy == UsGaap
        && row.PresentationContext == null
        && FinancialConceptAliases.TryResolve(DepreciationTotal.Alias, out var family)
        && family.Any(total => total.Taxonomy == FactTaxonomy.UsGaap && total.Tag == row.Concept);

    private static bool IsChargeLine(ReportedStatementRow row, int column) =>
        !row.IsAbstract
        && row.PresentationContext == null
        && column < row.Values.Count
        && row.Values[column] is { } value
        && value != 0m
        && (NamesCharge.IsMatch(row.Label ?? "") || NamesCharge.IsMatch(row.Concept ?? ""))
        && !NamesOtherCharge.IsMatch(row.Label ?? "")
        && !(row.Taxonomy == UsGaap && TagsOtherCharge.IsMatch(row.Concept ?? ""));

    /// <summary>
    /// True for one figure two places round differently: half a percent, as FIX's note states 62.4M for the 62.379M
    /// its statement prints.
    /// </summary>
    internal static bool IsSameFigure(decimal one, decimal other) =>
        Math.Abs(one - other) <= Math.Abs(other) / 200m;

    private static (DateOnly Start, DateOnly End, string Unit) PeriodOf(FinancialFact fact) =>
        (fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    // A copy keeps EF-tracked facts untouched.
    private static FinancialFact Sum(FinancialFact depreciation, FinancialFact amortization)
    {
        var sum = depreciation.RestampedAsComputed(
            depreciation.FiscalYear,
            depreciation.FiscalPeriod
        );
        sum.FinancialConceptId = ConceptId;
        sum.Value = depreciation.Value + amortization.Value;
        return sum;
    }
}
