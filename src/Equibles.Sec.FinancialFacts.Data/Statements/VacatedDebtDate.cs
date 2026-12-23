using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A date a debt alias's own figure leaves (<see cref="AnchoredStandIn.DropsFigures"/>), and which of its other figures
/// may read it. The next figure in line is often another debt, so one that cannot be proven leaves too, and the date is
/// empty: Kraft's current debt of -636M (30 June 2010) is followed by its whole debt schedule of 29,739M.
/// </summary>
public sealed class VacatedDebtDate
{
    // The alias's consolidated figures of the date, in the order a reader picks them.
    private readonly IReadOnlyList<FinancialFact> _figures;
    private readonly List<FinancialFact> _dropped;
    private readonly bool _asOriginallyReported;

    private VacatedDebtDate(
        IReadOnlyList<FinancialFact> figures,
        IReadOnlySet<AnchoredStandIn.FactKey> dropped,
        bool asOriginallyReported
    )
    {
        _figures = figures;
        _dropped = figures.Where(f => dropped.Contains(AnchoredStandIn.FactKey.Of(f))).ToList();
        _asOriginallyReported = asOriginallyReported;
    }

    /// <summary>The issuer and date.</summary>
    public (Guid EquityIssuerId, DateOnly PeriodEnd) Key =>
        (_figures[0].EquityIssuerId, _figures[0].PeriodEnd);

    /// <summary>The filings that state the date's figures, whose balance sheets prove or contradict them.</summary>
    public IEnumerable<string> AccessionNumbers =>
        _figures.Select(f => f.AccessionNumber).Distinct();

    /// <summary>
    /// The dates of <paramref name="facts"/>, an alias's consolidated balances, whose pick is one of
    /// <paramref name="dropped"/>. A date that reads another figure keeps it, whatever else leaves.
    /// </summary>
    public static List<VacatedDebtDate> Of(
        IEnumerable<FinancialFact> facts,
        IReadOnlySet<AnchoredStandIn.FactKey> dropped,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported
    ) =>
        facts
            .GroupBy(f => f.EquityIssuerId)
            .SelectMany(issuer =>
            {
                var units = new SeriesUnits(issuer.ToList());
                return issuer
                    .GroupBy(f => f.PeriodEnd)
                    .Select(date =>
                        FinancialFactSeriesShaper.ByAuthority(
                            date,
                            conceptPriority,
                            asOriginallyReported,
                            units
                        )
                    );
            })
            .Where(figures => dropped.Contains(AnchoredStandIn.FactKey.Of(figures[0])))
            .Select(figures => new VacatedDebtDate(figures, dropped, asOriginallyReported))
            .ToList();

    /// <summary>
    /// The date's remaining figures that may not read it: those of the wrong vintage (<see cref="KeepsVintage"/>), and,
    /// behind a figure below zero, those nothing proves (<see cref="IsProven"/>). <paramref name="presentedDebtOf"/>
    /// gives the debt the balance sheet of a figure's filing presents on its date, in its unit, or null.
    /// </summary>
    public List<FinancialFact> Refused(
        Func<FinancialFact, (decimal Value, decimal Precision)?> presentedDebtOf
    )
    {
        var refused = new List<FinancialFact>();
        var behindNegative = false;
        foreach (var figure in _figures)
        {
            if (_dropped.Contains(figure))
                behindNegative |= figure.Value < 0m;
            else if (
                !KeepsVintage(figure, presentedDebtOf)
                || (behindNegative && !IsProven(figure, presentedDebtOf))
            )
                refused.Add(figure);
        }
        return refused;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> may read the date given when it was filed. As originally reported, nothing
    /// filed after the figure it replaces may: Carriage Services' 528.3M (31 December 2025) is first stated in a 10-Q of
    /// the next year. Otherwise an older filing's figure gives way where the balance sheet of a newer filing whose
    /// figure left presents another amount: DuPont's 38,299M (31 December 2018) predates the separation its 2019 10-K
    /// restates that date for, at 12,624M. A form that ranks below the candidate's never outdates it, as it never
    /// outranks it in a pick: DuPont's 8-K of June 2021 recasts 31 December 2019.
    /// </summary>
    public bool KeepsVintage(
        FinancialFact candidate,
        Func<FinancialFact, (decimal Value, decimal Precision)?> presentedDebtOf
    ) =>
        _asOriginallyReported
            ? candidate.FiledDate <= _figures[0].FiledDate
            : !_dropped.Any(figure =>
                figure.FiledDate > candidate.FiledDate
                && FinancialFactSourcePriority.Rank(figure.Form)
                    <= FinancialFactSourcePriority.Rank(candidate.Form)
                && figure.Unit == candidate.Unit
                && presentedDebtOf(figure) is { } debt
                && Math.Abs(debt.Value - candidate.Value) > debt.Precision
            );

    // A figure is proven where it corrects the sign of one that left, under the same tag and unit (Exelon's 4,710M
    // beside -4,710M, 31 December 2019), or where a filing of the date presents it as the whole debt of the alias's
    // section, so a zero needs a balance sheet that states zero. The same amount under another tag proves nothing:
    // Dynatronics tags its 368K of current maturities at -368K as all its current debt, beside a 2.6M line of credit
    // (30 June 2011).
    private bool IsProven(
        FinancialFact figure,
        Func<FinancialFact, (decimal Value, decimal Precision)?> presentedDebtOf
    ) =>
        _dropped.Any(left =>
            left.Value < 0m
            && left.Value == -figure.Value
            && left.FinancialConceptId == figure.FinancialConceptId
            && left.Unit == figure.Unit
        )
        || _figures.Any(witness =>
            witness.Unit == figure.Unit
            && (!_asOriginallyReported || witness.FiledDate <= _figures[0].FiledDate)
            && presentedDebtOf(witness) is { } debt
            && Math.Abs(debt.Value - figure.Value) * 2 <= debt.Precision
        );
}
