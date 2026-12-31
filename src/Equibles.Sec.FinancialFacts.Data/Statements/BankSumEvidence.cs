using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The lines of a bank's income statement as its filings state them, each filing's column of one span read by itself.
/// A line a filing states twice at different amounts is unread, and a proof that needs it fails. A net interest tag that
/// the column's own arithmetic shows to hold interest before interest expense is read as that line.
/// </summary>
internal sealed class BankSumEvidence
{
    public const string NetInterest = "InterestIncomeExpenseNet";
    public const string Noninterest = "NoninterestIncome";
    public const string GrossInterest = "InterestAndDividendIncomeOperating";
    public const string InterestExpense = "InterestExpense";
    public const string AfterProvision = "InterestIncomeExpenseAfterProvisionForLoanLoss";
    public const string Costs = "NoninterestExpense";
    public const string Tax = "IncomeTaxExpenseBenefit";
    public const string Profit = "ProfitLoss";
    public const string DomesticPretax = PretaxPrefix + "Domestic";
    public const string ForeignPretax = PretaxPrefix + "Foreign";
    private const string PretaxPrefix = "IncomeLossFromContinuingOperationsBeforeIncomeTaxes";

    public static readonly string[] Provision =
    [
        "ProvisionForLoanLeaseAndOtherLosses",
        "ProvisionForLoanAndLeaseLosses",
        "ProvisionForLoanLossesExpensed",
    ];

    /// <summary>Securities gains a filing can show beside its noninterest income instead of inside it.</summary>
    public static readonly string[] SecuritiesGains =
    [
        "TradingGainsLosses",
        "TradingActivityGainsAndLossesNet",
        "AvailableForSaleSecuritiesGrossRealizedGainLossNet",
    ];

    /// <summary>
    /// Gains and losses on foreclosed property, which a filing can show among its costs and outside their total.
    /// </summary>
    public const string PropertyGains = "GainsLossesOnSalesOfOtherRealEstate";

    /// <summary>Noninterest income split in three, signed as filed, by a filing that states no total of it.</summary>
    public static readonly string[] NoninterestParts =
    [
        "NoninterestIncomeOther",
        "GainLossOnSaleOfOtherInvestments",
        "ImpairmentOfInvestments",
    ];

    public static readonly string[] Pretax =
    [
        "ResultsOfOperationsIncomeBeforeIncomeTaxes",
        PretaxPrefix + "MinorityInterestAndIncomeLossFromEquityMethodInvestments",
        PretaxPrefix + "ExtraordinaryItemsNoncontrollingInterest",
    ];

    public static readonly string[] Earnings = [Profit, "NetIncomeLoss"];

    /// <summary>The seven us-gaap tags that prove or veto a mistagged net interest column.</summary>
    public static readonly string[] NetInterestEvidenceTags =
    [
        NetInterest,
        InterestExpense,
        AfterProvision,
        GrossInterest,
        .. Provision,
    ];

    /// <summary>Every us-gaap tag a proof reads.</summary>
    public static readonly string[] Tags =
    [
        NetInterest,
        Noninterest,
        GrossInterest,
        InterestExpense,
        AfterProvision,
        Costs,
        Tax,
        DomesticPretax,
        ForeignPretax,
        PropertyGains,
        .. Provision,
        .. SecuritiesGains,
        .. NoninterestParts,
        .. Pretax,
        .. Earnings,
    ];

    /// <summary>
    /// One column whose net interest tag is proven by exact column arithmetic to hold gross interest.
    /// <see cref="CanDerive"/> additionally requires an unambiguous provision amount and an ISO currency unit.
    /// </summary>
    internal sealed record ProvenGrossColumn(
        Column Column,
        decimal Tagged,
        decimal InterestExpense,
        decimal AfterProvision,
        decimal? UnambiguousProvision,
        decimal ReconciledNet,
        IReadOnlyList<FinancialFact> EvidenceFacts
    )
    {
        public bool CanDerive =>
            UnambiguousProvision.HasValue && CurrencyUnits.IsCurrency(Column.Period.Unit);
    }

    private static readonly string[][] NegativeLines =
    [
        [GrossInterest],
        [InterestExpense, BankNoninterestEvidence.InterestExpenseOperatingTag],
        [NetInterest],
        [Noninterest],
        Provision,
        [Costs],
        Pretax,
        [Tax],
        Earnings,
    ];

    private readonly Dictionary<Column, Dictionary<string, List<FinancialFact>>> _columns;

    public BankSumEvidence(
        IEnumerable<(string Tag, FinancialFact Fact)> facts,
        BankSumEvidence original = null
    )
    {
        // A derived normalized net copy is never raw filed evidence.
        _columns = facts
            .Where(f => FiledBankRevenue.IsFiled(f.Fact) && !f.Fact.IsNormalizedNetInterest)
            .GroupBy(f => new Column(f.Fact))
            .ToDictionary(
                column => column.Key,
                column =>
                    column
                        .GroupBy(f => f.Tag)
                        .ToDictionary(tag => tag.Key, tag => tag.Select(f => f.Fact).ToList())
            );
        var rawNet = new Dictionary<Column, List<FinancialFact>>();
        foreach (var (column, lines) in _columns)
            if (lines.TryGetValue(NetInterest, out var nii))
                rawNet[column] = [.. nii];
        RawNetInterest = rawNet;

        var proven = Columns.Where(TagsGrossAsNet).ToList();
        ProvenGross = proven.ToDictionary(c => c, BuildProvenGross);

        // Another filing that tags the very figure for the period tags the same line, with or without the arithmetic.
        var disprovedBy = new Dictionary<Column, IReadOnlyList<ProvenGrossColumn>>();
        foreach (var column in Columns)
        {
            if (ProvenGross.TryGetValue(column, out var own))
            {
                disprovedBy[column] = [own];
                continue;
            }
            if (RawNetInterestAmount(column) is not { } tagged)
                continue;
            var matched = proven
                .Where(gross =>
                    gross.Period.IsSamePeriodAs(column.Period)
                    && ProvenGross[gross].Tagged == tagged
                )
                .Select(gross => ProvenGross[gross])
                .ToList();
            if (matched.Count > 0)
                disprovedBy[column] = matched;
        }
        DisprovedBy = disprovedBy;
        GrossInterestPartitions =
            original?.GrossInterestPartitions ?? BankGrossInterestPartition.Find(this, ProvenGross);
        GrossColumns = disprovedBy.Keys.Concat(GrossInterestPartitions.Keys).ToHashSet();
        foreach (var column in disprovedBy.Keys)
            if (_columns[column].Remove(NetInterest, out var gross))
                _columns[column].TryAdd(GrossInterest, gross);

        // The block establishes a veto collectively. It does not supply a gross line in any one column.
        foreach (var column in GrossInterestPartitions.Keys)
            if (_columns.TryGetValue(column, out var lines))
                lines.Remove(NetInterest);
    }

    /// <summary>
    /// The columns whose net interest tag holds interest income before interest expense: Washington Federal's 10-K for
    /// 2011 tags 663.560 million that, less 269.101 million of interest expense, is the 214.550 million after provision
    /// plus the 179.909 million provision.
    /// </summary>
    public IReadOnlySet<Column> GrossColumns { get; }

    /// <summary>Columns that independently satisfy <see cref="TagsGrossAsNet"/> in their own filing.</summary>
    internal IReadOnlyDictionary<Column, ProvenGrossColumn> ProvenGross { get; }

    /// <summary>For each vetoed column in <see cref="GrossColumns"/>, the proven column(s) that disprove it.</summary>
    internal IReadOnlyDictionary<Column, IReadOnlyList<ProvenGrossColumn>> DisprovedBy { get; }

    internal IReadOnlyDictionary<
        Column,
        BankGrossInterestPartition
    > GrossInterestPartitions { get; }

    /// <summary>Raw filed <see cref="NetInterest"/> facts per column before gross columns are moved to gross.</summary>
    internal IReadOnlyDictionary<Column, List<FinancialFact>> RawNetInterest { get; }

    internal decimal? RawNetInterestAmount(Column column) =>
        RawNetInterest.TryGetValue(column, out var facts)
        && facts.Select(f => f.Value).Distinct().ToList() is [var amount]
            ? amount
            : null;

    private ProvenGrossColumn BuildProvenGross(Column column)
    {
        var tagged = Amount(column, NetInterest).Value;
        var expense = Amount(column, InterestExpense).Value;
        var after = Amount(column, AfterProvision).Value;
        var expectedProvision = tagged - expense - after;
        var unambiguousProvision =
            Amount(column, Provision) is { } single && single == expectedProvision
                ? single
                : (decimal?)null;
        var evidence = new List<FinancialFact>();
        evidence.AddRange(Facts(column, NetInterest));
        evidence.AddRange(Facts(column, InterestExpense));
        evidence.AddRange(Facts(column, AfterProvision));
        evidence.AddRange(Facts(column, Provision).Where(f => f.Value == expectedProvision));
        if (States(column, GrossInterest))
            evidence.AddRange(Facts(column, GrossInterest));
        return new ProvenGrossColumn(
            column,
            tagged,
            expense,
            after,
            unambiguousProvision,
            tagged - expense,
            evidence
        );
    }

    // Every stated provision is asked, since the figure is known not to be net by any of them. One that makes the tag
    // net after all, or an interest income stated apart from it, leaves the tag as filed.
    private bool TagsGrossAsNet(Column column)
    {
        if (
            Amount(column, NetInterest) is not { } tagged
            || Amount(column, InterestExpense) is not (> 0m and var expense)
            || Amount(column, AfterProvision) is not { } after
            || States(column, GrossInterest) && Amount(column, GrossInterest) != tagged
        )
            return false;
        var provisions = Facts(column, Provision).ConvertAll(f => f.Value);
        return provisions.Contains(tagged - expense - after)
            && !provisions.Contains(tagged - after);
    }

    /// <summary>One filing's statement of one span.</summary>
    public readonly record struct Column(
        string Accession,
        DateOnly Filed,
        DocumentType Form,
        RevenuePeriod Period
    )
    {
        public Column(FinancialFact fact)
            : this(fact.AccessionNumber, fact.FiledDate, fact.Form, RevenuePeriod.Of(fact)) { }

        public bool IsQuarter =>
            Period.Days
                is >= FiscalPeriodSpanDays.MinQuarter
                    and <= FiscalPeriodSpanDays.MaxQuarter;

        public bool IsYear =>
            Period.Days is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

        public bool IsPeriodic => Rank == 0;

        public int Rank => FinancialFactSourcePriority.Rank(Form, Period.Start, Period.End);

        public Column For(RevenuePeriod period) => this with { Period = period };
    }

    public IEnumerable<Column> Columns => _columns.Keys;

    public bool States(Column column, params string[] tags) =>
        _columns.TryGetValue(column, out var lines) && tags.Any(lines.ContainsKey);

    /// <summary>The one amount the column states under any of the tags; null where it states none, or two.</summary>
    public decimal? Amount(Column column, params string[] tags) =>
        _columns.TryGetValue(column, out var lines)
        && tags.Where(lines.ContainsKey)
            .SelectMany(tag => lines[tag])
            .Select(f => f.Value)
            .Distinct()
            .ToList()
            is [var amount]
            ? amount
            : null;

    public List<FinancialFact> Facts(Column column, params string[] tags) =>
        _columns.TryGetValue(column, out var lines)
            ? [.. tags.Where(lines.ContainsKey).SelectMany(tag => lines[tag])]
            : [];

    internal sealed record NegativeColumn(
        Column Column,
        FinancialFact Interest,
        FinancialFact Other,
        decimal Total,
        decimal Provision,
        IReadOnlyList<decimal?> Amounts
    );

    internal IEnumerable<NegativeColumn> ReconciledNegativeColumns()
    {
        foreach (var column in Columns)
        {
            if (
                !(
                    FinancialFactSourcePriority.IsAnnualPeriodicForm(column.Form)
                    || FinancialFactSourcePriority.IsInterimPeriodicForm(column.Form)
                )
                || !CurrencyUnits.IsCurrency(column.Period.Unit)
                || GrossColumns.Contains(column)
                || Amount(column, NetInterest) + Amount(column, Noninterest)
                    is not (< 0m and var total)
            )
                continue;

            var amounts = NegativeLines.Select(tags => Amount(column, tags)).ToArray();
            if (
                amounts
                    is not [
                        decimal gross,
                        decimal interestExpense,
                        decimal net,
                        decimal other,
                        decimal provision,
                        decimal costs,
                        decimal pretax,
                        decimal tax,
                        decimal earnings,
                    ]
                || gross - interestExpense != net
                || net + other - provision - costs != pretax
                || pretax - tax != earnings
                || States(column, AfterProvision)
                    && Amount(column, AfterProvision) != net - provision
            )
                continue;

            var interest = Facts(column, NetInterest)[0];
            var noninterest = Facts(column, Noninterest)[0];
            if (
                interest.DocumentId is not { } document
                || document == Guid.Empty
                || interest.FiscalYear <= 0
                || !(
                    column.IsYear && interest.FiscalPeriod == SecFiscalPeriod.FullYear
                    || column.IsQuarter
                        && interest.FiscalPeriod is >= SecFiscalPeriod.Q1 and <= SecFiscalPeriod.Q4
                )
                || column.Period.End > column.Filed
            )
                continue;

            // Every witness belongs to the exact filed column, including repeated tags for one amount.
            var witnesses = NegativeLines
                .SelectMany(tags => Facts(column, tags))
                .Concat(Facts(column, AfterProvision));
            if (
                witnesses.All(f =>
                    f.DocumentId == document
                    && f.FiscalYear == interest.FiscalYear
                    && f.FiscalPeriod == interest.FiscalPeriod
                    && f.WorkedOutFrom == null
                    && f.RestampedFrom == null
                    && f.Source
                        is FinancialFactSource.CompanyFacts
                            or FinancialFactSource.FilingXbrl
                )
            )
                yield return new(column, interest, noninterest, total, provision, amounts);
        }
    }

    internal bool ConflictsWith(NegativeColumn proof, Column other) =>
        GrossColumns.Contains(other)
        || NegativeLines
            .Where(
                (tags, index) => States(other, tags) && Amount(other, tags) != proof.Amounts[index]
            )
            .Any()
        || States(other, AfterProvision)
            && Amount(other, AfterProvision) != proof.Interest.Value - proof.Provision;

    /// <summary>
    /// The four back-to-back quarters the column's own filing states net interest income for, and their year. Null
    /// unless the filing states exactly one such year around the column.
    /// </summary>
    public (Column Year, List<Column> Quarters)? YearOf(Column column)
    {
        var own = Columns
            .Where(c =>
                c == column.For(c.Period)
                && (c.Period.IssuerId, c.Period.Unit)
                    == (column.Period.IssuerId, column.Period.Unit)
                && States(c, NetInterest, Noninterest)
            )
            .OrderBy(c => c.Period.Start)
            .ToList();
        var years = own.FindAll(c =>
                c.IsYear
                && c.Period.Start <= column.Period.Start
                && c.Period.End >= column.Period.End
            )
            .ConvertAll(year =>
                (
                    Year: year,
                    Quarters: own.FindAll(c =>
                        c.IsQuarter
                        && c.Period.Start >= year.Period.Start
                        && c.Period.End <= year.Period.End
                    )
                )
            )
            .FindAll(year =>
                year.Quarters.Count == 4
                && year.Quarters.Contains(column)
                && year.Quarters[0].Period.Start == year.Year.Period.Start
                && year.Quarters[3].Period.End == year.Year.Period.End
                && Enumerable
                    .Range(1, 3)
                    .All(i =>
                        year.Quarters[i].Period.Start == year.Quarters[i - 1].Period.End.AddDays(1)
                    )
            );
        return years.Count == 1 ? years[0] : null;
    }
}
