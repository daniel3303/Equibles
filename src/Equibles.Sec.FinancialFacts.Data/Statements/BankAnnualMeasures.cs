using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// What a bank's filings prove of the annual totals one reading shows: revenue net of interest expense, before it, net of
/// the loan-loss provision as well, or none of these. A figure keeps its amount, its filing and its date; only what may be compared or added up depends on this.
/// <para>
/// A later annual report can repeat a year's total without the lines that say which measure it is. The current reading
/// then takes the measure, and nothing else, from the earlier annual report that proves it. First BanCorp's reports filed
/// in 2014 and 2015 prove its 630.299 million for 2013 to be before interest expense; the one of 2016 repeats the amount
/// without the noninterest income.
/// </para>
/// </summary>
public sealed class BankAnnualMeasures
{
    private readonly BankAnnualBasis _basis;
    private readonly Func<FinancialFact, BankRevenueBasis?> _stated;
    private readonly Func<FinancialFact, bool> _namesNet;
    private readonly ILookup<Column, FinancialFact> _named;
    private readonly ILookup<Column, FinancialFact> _after;
    private readonly ILookup<Column, FinancialFact> _provisions;
    private readonly ILookup<Column, FinancialFact> _interestIncome;
    private readonly List<FinancialFact> _filed;
    private readonly bool _asOriginallyReported;
    private readonly Dictionary<FinancialFact, IReadOnlyList<BankRevenueBasis>> _read = new(
        ReferenceEqualityComparer.Instance
    );
    private readonly Lazy<HashSet<(Guid Issuer, string Unit)>> _mixed;

    /// <param name="provisionLines">The filings' rows under <see cref="BankProvisionLines.Tags"/>.</param>
    /// <param name="interestIncome">The filings' lines of interest income before interest expense.</param>
    /// <param name="stated">The measure of a total whose filing tags gross interest as net.</param>
    /// <param name="namesNet">Whether a total's tag names revenue net of interest expense.</param>
    /// <param name="tagged">Every filed total of the revenue alias. Only its own report's are read beside a figure.</param>
    /// <param name="revenue">The filed totals that can stand as revenue; empty for the original reading.</param>
    /// <param name="shown">The rows the reading shows.</param>
    internal BankAnnualMeasures(
        BankAnnualBasis basis,
        IReadOnlyCollection<(string Tag, FinancialFact Fact)> provisionLines,
        IReadOnlyCollection<FinancialFact> interestIncome,
        Func<FinancialFact, BankRevenueBasis?> stated,
        Func<FinancialFact, bool> namesNet,
        IReadOnlyCollection<FinancialFact> tagged,
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> shown,
        bool asOriginallyReported
    )
    {
        _basis = basis;
        _stated = stated;
        _namesNet = namesNet;
        _named = tagged
            .Where(f => FiledBankRevenue.IsFiled(f) && namesNet(f))
            .ToLookup(f => new Column(f));
        var lines = provisionLines
            .Where(line => FiledBankRevenue.IsFiled(line.Fact))
            .ToLookup(line => line.Tag == BankProvisionLines.AfterProvisionTag, line => line.Fact);
        _after = lines[true].ToLookup(f => new Column(f));
        _provisions = lines[false].ToLookup(f => new Column(f));
        _interestIncome = interestIncome
            .Where(FiledBankRevenue.IsFiled)
            .ToLookup(f => new Column(f));
        _filed = [.. revenue.Select(BankAnnualBasis.FiledTotal).OfType<FinancialFact>()];
        _asOriginallyReported = asOriginallyReported;
        _mixed = new(() =>
            [
                .. _filed
                    .Concat(shown.Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear))
                    .GroupBy(f => (f.EquityIssuerId, f.Unit))
                    .Where(history => AreTwoMeasures(history.Select(MeasuresOf)))
                    .Select(history => history.Key),
            ]
        );
    }

    /// <summary>
    /// The proven measure of an annual total; null where nothing on record proves one, or where the total is either
    /// (<see cref="IsEither"/>). A total of a year whose report files a loan-loss provision of zero reads as the net one it
    /// is, though <see cref="IsAfterProvision"/> holds for it too.
    /// </summary>
    public BankRevenueBasis? BasisOf(FinancialFact annual) =>
        !IsEither(annual) && MeasuresOf(annual) is [var measure, ..] ? measure : null;

    // Every measure the total is. A filed interest expense, or a filed provision, of zero makes two of them one amount.
    // The total after a provision is that measure alone, however near another one it comes.
    private IReadOnlyList<BankRevenueBasis> MeasuresOf(FinancialFact annual)
    {
        if (annual == null)
            return [];
        if (!_read.TryGetValue(annual, out var measures))
            _read[annual] = measures = Read(annual);
        return measures;
    }

    private IReadOnlyList<BankRevenueBasis> Read(FinancialFact annual) =>
        Proven(annual) is { Count: > 0 } own ? own : Carried(annual);

    // What the total's own report proves of it. A total after the provision is that one alone, however near another
    // measure it comes, also where a later report asks this one.
    private IReadOnlyList<BankRevenueBasis> Proven(FinancialFact annual)
    {
        var isAfterProvision = _basis.IsAfterProvision(annual, _after);
        if (isAfterProvision && !_basis.HasEqualInterestLines(annual, _after))
            return [BankRevenueBasis.AfterProvision];
        var stated = WithinStatedPrecision(annual);
        var hasNoExpense = _basis.HasNoInterestExpense(annual, _named) || stated.Count > 1;
        List<BankRevenueBasis> measures = hasNoExpense
            ? [BankRevenueBasis.Net, BankRevenueBasis.BeforeInterest]
            : [.. new[] { Own(annual, stated) }.OfType<BankRevenueBasis>()];
        if (isAfterProvision && BankAnnualBasis.StatesNoProvision(annual, _after, _provisions))
            measures.Add(BankRevenueBasis.AfterProvision);
        return measures;
    }

    private static bool AreTwoMeasures(IEnumerable<IReadOnlyList<BankRevenueBasis>> totals)
    {
        var proven = totals.Where(measures => measures.Count > 0).ToList();
        return proven.Count > 0
            && !proven[0].Any(measure => proven.TrueForAll(other => other.Contains(measure)));
    }

    /// <summary>
    /// Whether the year's report states no interest expense, so that its total is the one before it and the one after it
    /// alike. Such a year goes with a total of either. It says nothing of the loan-loss provision.
    /// </summary>
    public bool IsEither(FinancialFact annual) =>
        MeasuresOf(annual).Contains(BankRevenueBasis.Net)
        && MeasuresOf(annual).Contains(BankRevenueBasis.BeforeInterest);

    /// <summary>
    /// Whether the total is net of the loan-loss provision as well as of interest expense. Such a total compares only with
    /// another one, unless its report files the provision at zero: then it is the net total too.
    /// </summary>
    public bool IsAfterProvision(FinancialFact annual) =>
        MeasuresOf(annual).Contains(BankRevenueBasis.AfterProvision);

    /// <summary>
    /// Whether the total's own report states every line and they add up to no measure. QCR's 137,502,624 for 2016
    /// stands beside lines that make 137,504,610 before interest expense, so no earlier report speaks for it either.
    /// </summary>
    public bool IsContradicted(FinancialFact annual) =>
        MeasuresOf(annual).Count == 0
        && BankAnnualBasis.FiledTotal(annual) is { } filed
        && _basis.Contradicts(filed, _named, _interestIncome);

    /// <summary>
    /// Whether the bank's annual history in one currency proves two measures, so that an unproven total can be either.
    /// It is every total on record in this reading, never only the rows a request asks for.
    /// </summary>
    public bool HoldsBothMeasures(Guid issuerId, string unit) =>
        _mixed.Value.Contains((issuerId, unit));

    /// <summary>
    /// Whether two annual totals of one bank are one measure. Only the two ends count: a change of measure between them
    /// leaves two ends of one measure comparable.
    /// </summary>
    public BankMeasureComparison Compare(FinancialFact row, FinancialFact earlier) =>
        Compare([row, earlier]);

    /// <summary>
    /// The same for every figure a sum, an average or a window is made of. It permits no calculation by itself: the
    /// periods still have to fit together.
    /// </summary>
    public BankMeasureComparison Compare(IReadOnlyCollection<FinancialFact> annuals)
    {
        var measures = annuals.Select(MeasuresOf).ToList();
        if (AreTwoMeasures(measures))
            return BankMeasureComparison.Changed;
        if (measures.TrueForAll(own => own.Count > 0))
            return BankMeasureComparison.Same;
        // Few banks total after the provision, so beside such a total nothing vouches for an unproven one.
        var isAfterProvisionAlone = measures.Exists(own =>
            own is [BankRevenueBasis.AfterProvision]
        );
        return
            isAfterProvisionAlone
            || annuals.Any(f => IsContradicted(f) || HoldsBothMeasures(f.EquityIssuerId, f.Unit))
            ? BankMeasureComparison.Unconfirmed
            : BankMeasureComparison.Unquestioned;
    }

    private BankRevenueBasis? Own(
        FinancialFact annual,
        IReadOnlyList<BankRevenueBasis> stated
    )
    {
        var basis = _basis.Classify(annual) ?? _stated(annual);
        if (basis == null && BankAnnualBasis.FiledTotal(annual) is { } filed)
            basis =
                _basis.IsAboveNamedNet(filed, _named) ? BankRevenueBasis.BeforeInterest
                : stated is [var measure] ? measure
                : null;
        // A tag that names net revenue cannot hold the amount before interest expense, whatever adds up.
        return basis == BankRevenueBasis.BeforeInterest && _namesNet(annual) ? null : basis;
    }

    private IReadOnlyList<BankRevenueBasis> WithinStatedPrecision(FinancialFact annual) =>
        BankAnnualBasis.FiledTotal(annual) is { } filed
            ? _basis.WithinStatedPrecision(filed, _named, _interestIncome)
            : [];

    // What an earlier annual report proves of the very amount, by its lines and under a tag that allows it, where no
    // report since states the year, or a line of it, otherwise. A report that only comes near a measure lends none, but
    // still disputes another, and so does one that proves a total after the provision. The original reading knows only the
    // figure's own filing.
    private IReadOnlyList<BankRevenueBasis> Carried(FinancialFact annual)
    {
        if (
            _asOriginallyReported
            || BankAnnualBasis.FiledTotal(annual) is not { } filed
            || !_basis.LacksOperands(filed)
        )
            return [];
        var column = new Column(filed);
        var versions = _filed.FindAll(f =>
            new Column(f).Period.IsSamePeriodAs(column.Period)
            && StatementQuarterDerivation.OneBasis(f, filed)
        );
        var witnesses = versions
            .Where(f =>
                f.FinancialConceptId == filed.FinancialConceptId
                && f.DimensionsKey == filed.DimensionsKey
                && f.Value == filed.Value
                && new Column(f) is var own
                && own.Period == column.Period
                && own.Filed < column.Filed
                && own.Rank <= column.Rank
            )
            .Select(f => (Fact: f, Measures: Proven(f)))
            .Where(witness => witness.Measures.Count > 0)
            .OrderByDescending(witness => witness.Fact.FiledDate)
            .ThenByDescending(witness => witness.Fact.AccessionNumber, StringComparer.Ordinal)
            .ToList();
        if (witnesses.Count == 0)
            return [];
        List<BankRevenueBasis> lent =
        [
            .. witnesses[0].Measures.Where(m => m != BankRevenueBasis.AfterProvision),
        ];
        if (!witnesses.TrueForAll(w => lent.TrueForAll(w.Measures.Contains) && Lends(w.Measures)))
            return [];
        var witness = witnesses.Find(w => IsProvenByItsLines(w.Fact)).Fact;
        if (witness == null || !_basis.KeepsLines(witness))
            return [];
        return versions.Where(f => f.FiledDate >= witness.FiledDate).All(Agrees) ? lent : [];

        bool Lends(IReadOnlyList<BankRevenueBasis> measures) =>
            lent.Count > 0
            && measures.Count(m => m != BankRevenueBasis.AfterProvision) == lent.Count;

        bool IsProvenByItsLines(FinancialFact fact) =>
            lent.Exists(measure => _basis.Proves(fact, measure))
            || lent.Intersect(WithinStatedPrecision(fact)).Any();

        bool Agrees(FinancialFact fact) =>
            fact.FinancialConceptId == filed.FinancialConceptId
                ? fact.Value == filed.Value
                    && !_basis.Contradicts(fact, _named, _interestIncome)
                // Another tag may state the other measure, never another amount of this one.
                : fact.Value == filed.Value || !lent.Intersect(Proven(fact)).Any();
    }
}
