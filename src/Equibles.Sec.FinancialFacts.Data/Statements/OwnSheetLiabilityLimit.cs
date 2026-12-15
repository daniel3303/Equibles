using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The liability lines of one issuer that stand above twice their own filing's total liabilities and ten times its
/// total assets at that date: the line or the totals are off. The import's vote counts none of them, and
/// <see cref="BalanceSheetEvaluator"/> refuses one only once its own proof names the line.
/// </summary>
/// <remarks>
/// The limits leave an insolvent filer's debt, a typo just past the total (Alpha Investment's current liabilities of
/// 5,019,540 beside 5,019,440) and a line beside one mis-tagged total. A filing that does not state both totals at the
/// date is not judged, nor is one with a total at any date a scale factor below another filing's: its totals carry the
/// error, not its lines (Atrion's FY2023 10-K tagged total assets of 260,825 beside its earlier filings' 264,712,000).
/// </remarks>
public static class OwnSheetLiabilityLimit
{
    private const decimal LimitToLiabilities = 2m;
    private const decimal LimitToAssets = 10m;

    private static readonly HashSet<(FactTaxonomy, string)> Lines =
    [
        .. FinancialStatementConcepts
            .LiabilityComponents.SelectMany(line => line.Concepts)
            .Select(concept => (concept.Taxonomy, concept.Tag)),
        .. BalanceSheetDebtConcepts.Debt.Select(tag => (FactTaxonomy.UsGaap, tag)),
    ];

    private static readonly HashSet<(FactTaxonomy, string)> Liabilities = Concepts(
        "total-liabilities"
    );

    private static readonly HashSet<(FactTaxonomy, string)> Assets = Concepts("total-assets");

    /// <summary>Every concept <see cref="Above"/> reads.</summary>
    public static IReadOnlySet<(FactTaxonomy Taxonomy, string Tag)> ConceptsRead { get; } =
        new HashSet<(FactTaxonomy, string)>([.. Lines, .. Liabilities, .. Assets]);

    /// <summary>The lines above the limit, as the instances given.</summary>
    public static IEnumerable<BalanceSheetFigure> Above(
        IReadOnlyCollection<BalanceSheetFigure> figures
    )
    {
        var liabilitiesTotals = TotalsByFilingDate(figures, Liabilities);
        var assetsTotals = TotalsByFilingDate(figures, Assets);
        var understated = UnderstatedTotals(liabilitiesTotals)
            .Concat(UnderstatedTotals(assetsTotals))
            .ToHashSet();
        return figures.Where(figure =>
            figure.Value > 0
            && Lines.Contains((figure.Taxonomy, figure.Tag))
            && !understated.Contains(figure.Accession)
            && liabilitiesTotals.TryGetValue(Sheet(figure), out var liabilities)
            && assetsTotals.TryGetValue(Sheet(figure), out var assets)
            && Exceeds(figure.Value, liabilities, assets)
        );
    }

    /// <summary>The limit itself, for a line against the totals that bound it.</summary>
    public static bool Exceeds(decimal line, decimal liabilities, decimal assets) =>
        line > LimitToLiabilities * liabilities && line > LimitToAssets * assets;

    private static (string Accession, DateOnly Date, string Unit) Sheet(
        BalanceSheetFigure figure
    ) => (figure.Accession, figure.Date, figure.Unit);

    // The larger figure when a filing states two, so a disagreement inside it never makes a line look impossible.
    private static Dictionary<
        (string Accession, DateOnly Date, string Unit),
        decimal
    > TotalsByFilingDate(
        IEnumerable<BalanceSheetFigure> figures,
        HashSet<(FactTaxonomy, string)> concepts
    ) =>
        figures
            .Where(figure => concepts.Contains((figure.Taxonomy, figure.Tag)))
            .GroupBy(Sheet)
            .ToDictionary(sheet => sheet.Key, sheet => sheet.Max(figure => figure.Value));

    // Filings with a total a scale factor below another filing's of the same date. Compared once per distinct value:
    // hundreds of filings may restate one date.
    private static IEnumerable<string> UnderstatedTotals(
        Dictionary<(string Accession, DateOnly Date, string Unit), decimal> totals
    ) =>
        totals
            .GroupBy(total => (total.Key.Date, total.Key.Unit))
            .SelectMany(date =>
            {
                var values = date.Select(total => total.Value).Distinct().ToList();
                var low = values
                    .Where(value =>
                        values.Exists(other => other > value && ScaleErrors.IsScaleOf(value, other))
                    )
                    .ToHashSet();
                return date.Where(total => low.Contains(total.Value));
            })
            .Select(total => total.Key.Accession);

    private static HashSet<(FactTaxonomy, string)> Concepts(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts)
            ? concepts.Select(concept => (concept.Taxonomy, concept.Tag)).ToHashSet()
            : [];
}
