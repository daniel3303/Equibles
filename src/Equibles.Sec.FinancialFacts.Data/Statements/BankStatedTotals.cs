using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The revenue of a bank whose filing prints its total noninterest income under another tag in its own income statement
/// (<see cref="BankStatedCandidates"/>): Banner tags 27.173 million of it as operating income in its 10-Q for June 2022,
/// beside 129.011 million of net interest income and 11.000 million of deposit fees, which alone carry a revenue tag.
/// <para>
/// They only fill periods a finished reading leaves empty. They take no part in its selection and nothing is worked
/// out from them, so no fourth quarter follows from three of them. Each keeps the filing and day it was read from:
/// a comparative column proves its period from its own day on, never from the day the period was first reported.
/// </para>
/// </summary>
public sealed class BankStatedTotals
{
    public static readonly BankStatedTotals None = new([]);

    /// <summary>The us-gaap tag such a statement gives the total. The tag alone says nothing: it is operating income elsewhere.</summary>
    public const string TotalTag = "OperatingIncomeLoss";

    private static readonly Dictionary<Guid, int> Priority = new() { [BankTopLine.ConceptId] = 0 };

    private readonly List<Proven> _proven;

    internal BankStatedTotals(List<Proven> proven) => _proven = proven;

    /// <summary>A printed total proved by its own filing, with the first date it loses precedence.</summary>
    /// <param name="Total">The revenue figure and filing that prove it.</param>
    /// <param name="ContradictedOn">The first filing date that contradicts or supersedes the printed total.</param>
    internal sealed record Proven(FinancialFact Total, DateOnly? ContradictedOn);

    /// <summary>Whether a figure is one of these totals, which no component's own facts can confirm.</summary>
    public static bool IsStated(FinancialFact fact) => fact?.BankParts is { IsStated: true };

    /// <summary>One issuer's totals.</summary>
    public BankStatedTotals For(Guid issuerId) =>
        new(_proven.FindAll(p => p.Total.EquityIssuerId == issuerId));

    /// <summary>
    /// The rows with one total for each period they lack. A period its filings total differently stays empty. As
    /// originally reported, only what was filed by the total's own day can contradict it.
    /// </summary>
    /// <param name="rows">One issuer's finished rows, each figure worked out among them included.</param>
    /// <param name="asOriginallyReported">Whether to use the earliest available filing for each period.</param>
    /// <param name="formFilter">The filing form the reading selects, when specified.</param>
    public List<FinancialFact> Fill(
        List<FinancialFact> rows,
        bool asOriginallyReported = false,
        DocumentType formFilter = null
    ) => Fill(rows, asOriginallyReported, formFilter, [], replacedYears: null);

    /// <summary>
    /// Fills a statement series and records the years whose derived fourth quarters use a replaced figure.
    /// A fourth quarter held by the fiscal-year rule can name a replaced year without taking a slot in the series.
    /// </summary>
    public List<FinancialFact> FillForStatement(
        List<FinancialFact> rows,
        IReadOnlyCollection<FinancialFact> baselineFourths,
        ISet<int> replacedYears
    ) => Fill(rows, asOriginallyReported: false, formFilter: null, baselineFourths, replacedYears);

    private List<FinancialFact> Fill(
        List<FinancialFact> rows,
        bool asOriginallyReported,
        DocumentType formFilter,
        IReadOnlyCollection<FinancialFact> baselineFourths,
        ISet<int> replacedYears
    )
    {
        var missing = _proven
            .Where(p =>
                p.ContradictedOn is not { } day || asOriginallyReported && day > p.Total.FiledDate
            )
            .Select(p => p.Total)
            .Where(total => IsMissing(total, rows, asOriginallyReported))
            .ToList();
        // BankStatedCandidates.IsLabelledAsItsSpan already requires annual spans or explicitly labelled quarters.
        var additions = FlowFactRows.Pick(
            missing,
            Priority,
            asOriginallyReported,
            formFilter,
            yearsFromReports: false
        );
        if (additions.Count == 0)
            return rows;

        // A remainder against a superseded release no longer reconciles with the shown rows.
        var replaced = rows.Where(row =>
                additions.Exists(total => CanReplace(row, total, asOriginallyReported))
            )
            .Select(VersionOf)
            .ToHashSet();
        if (replacedYears != null && replaced.Count > 0)
            replacedYears.UnionWith(
                rows.Concat(baselineFourths)
                    .Where(row =>
                        row.FiscalPeriod == SecFiscalPeriod.Q4
                        && row.WorkedOutFrom != null
                        && UsesReplacedFigure(row)
                    )
                    .Select(row => row.FiscalYear)
            );
        return [.. rows.Where(row => !UsesReplacedFigure(row)), .. additions];

        static (Column Filing, Guid Concept, decimal Value) VersionOf(FinancialFact fact) =>
            (new Column(fact), fact.FinancialConceptId, fact.Value);

        bool UsesReplacedFigure(FinancialFact fact) =>
            replaced.Count > 0
            && (
                replaced.Contains(VersionOf(fact))
                || fact.WorkedOutFrom?.Any(UsesReplacedFigure) == true
            );
    }

    /// <summary>
    /// Whether the rows show nothing for the figure's fiscal period or for its dates, and nothing but bank sums in its
    /// fiscal year, which keeps one measure.
    /// </summary>
    public static bool IsMissing(FinancialFact figure, IEnumerable<FinancialFact> rows) =>
        IsMissing(figure, rows, asOriginallyReported: false);

    /// <summary>Whether the period needs a total or holds only a lower-priority computed sum.</summary>
    public static bool IsMissing(
        FinancialFact figure,
        IEnumerable<FinancialFact> rows,
        bool asOriginallyReported
    ) =>
        !rows.Any(row =>
            row.EquityIssuerId == figure.EquityIssuerId
            && PreventsFill(row, figure)
            && !CanReplace(row, figure, asOriginallyReported)
        );

    /// <summary>
    /// Include potential replacements for the filed inputs of requested calculations. Callers still
    /// apply their output filter after filling and removing dependent rows.
    /// </summary>
    public static Func<FinancialFact, bool> ScopeWithInputs(
        IEnumerable<FinancialFact> rows,
        Func<FinancialFact, bool> inScope,
        bool asOriginallyReported
    )
    {
        var inputs = rows.Where(inScope)
            .SelectMany(Inputs)
            .Where(f => f.Form != null && f.FinancialConceptId == BankTopLine.ConceptId)
            .ToList();
        return figure =>
            inScope(figure)
            || inputs.Exists(input => CanReplace(input, figure, asOriginallyReported));

        static IEnumerable<FinancialFact> Inputs(FinancialFact row) =>
            row.WorkedOutFrom?.SelectMany(input => new[] { input }.Concat(Inputs(input))) ?? [];
    }

    // A lower-priority release can be the earliest evidence but cannot displace a periodic
    // statement in the current reading. The date of the release is never moved.
    private static bool CanReplace(
        FinancialFact row,
        FinancialFact figure,
        bool asOriginallyReported
    ) =>
        row.FinancialConceptId == BankTopLine.ConceptId
        && row.Form != null
        && RevenuePeriod.Of(row) == RevenuePeriod.Of(figure)
        && row.FiscalYear == figure.FiscalYear
        && row.FiscalPeriod == figure.FiscalPeriod
        && FinancialFactSourcePriority.Rank(row.Form, row.PeriodStart, row.PeriodEnd)
            > FinancialFactSourcePriority.Rank(figure.Form, figure.PeriodStart, figure.PeriodEnd)
        && (!asOriginallyReported || figure.FiledDate <= row.FiledDate);

    private static bool PreventsFill(FinancialFact row, FinancialFact figure)
    {
        var sameFiscalYear = row.FiscalYear == figure.FiscalYear;
        var sameFiscalSlot = sameFiscalYear && row.FiscalPeriod == figure.FiscalPeriod;
        var yearUsesAnotherMeasure =
            sameFiscalYear && row.FinancialConceptId != BankTopLine.ConceptId;
        return sameFiscalSlot
            || yearUsesAnotherMeasure
            || RevenuePeriod.Of(row).IsSamePeriodAs(RevenuePeriod.Of(figure));
    }
}
