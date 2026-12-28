using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The revenue of a bank whose filings never tag noninterest income but print its total in their own income statement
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

    /// <param name="ContradictedOn">The day a filing first states another total for the period; null where none does.</param>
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
    public List<FinancialFact> Fill(
        List<FinancialFact> rows,
        bool asOriginallyReported = false,
        DocumentType formFilter = null
    )
    {
        var missing = _proven
            .Where(p =>
                p.ContradictedOn is not { } day || asOriginallyReported && day > p.Total.FiledDate
            )
            .Select(p => p.Total)
            .Where(total => IsMissing(total, rows))
            .ToList();
        return missing.Count == 0
            ? rows
            : [.. rows, .. FlowFactRows.Pick(missing, Priority, asOriginallyReported, formFilter)];
    }

    /// <summary>
    /// Whether the rows show nothing for the figure's fiscal period or for its dates, and nothing but bank sums in its
    /// fiscal year, which keeps one measure.
    /// </summary>
    public static bool IsMissing(FinancialFact figure, IEnumerable<FinancialFact> rows) =>
        !rows.Any(row =>
            row.EquityIssuerId == figure.EquityIssuerId
            && (
                row.FiscalYear == figure.FiscalYear
                    && (
                        row.FiscalPeriod == figure.FiscalPeriod
                        || row.FinancialConceptId != BankTopLine.ConceptId
                    )
                || RevenuePeriod.Of(row).IsSamePeriodAs(RevenuePeriod.Of(figure))
            )
        );
}
