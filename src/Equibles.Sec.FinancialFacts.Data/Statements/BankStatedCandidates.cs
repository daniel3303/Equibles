using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The columns of bank filings that state no noninterest income for a period a reader shows no revenue for, and may
/// print it all the same (<see cref="BankStatedTotals"/>). They are read from the lines a caller already holds, so an
/// issuer without one costs no query; what they still need is asked by issuer, date and accession.
/// </summary>
public sealed class BankStatedCandidates
{
    private readonly List<Candidate> _columns;

    private BankStatedCandidates(List<Candidate> columns) => _columns = columns;

    /// <summary>A filing column that can prove the missing line when read against its statement.</summary>
    /// <param name="Evidence">The issuer's filed statement facts.</param>
    /// <param name="Column">The exact span, currency and filing of the candidate.</param>
    /// <param name="NetInterest">Its filed net interest income.</param>
    /// <param name="SupersededOn">When other filed facts first take precedence over the printed total.</param>
    /// <param name="Total">The same column's figure under <see cref="BankStatedTotals.TotalTag"/>, once it is read.</param>
    /// <param name="Totals">The figures under that tag used to check competing periods and filings.</param>
    private sealed record Candidate(
        BankSumEvidence Evidence,
        Column Column,
        FinancialFact NetInterest,
        DateOnly? SupersededOn,
        FinancialFact Total = null,
        ILookup<Column, FinancialFact> Totals = null
    );

    /// <summary>What one filing says of a period's two lines, each at every amount it gives.</summary>
    private sealed record PeriodFiling(Column Column, List<decimal> Interest, List<decimal> Other)
    {
        public decimal? Total =>
            Interest.Count == 1 && Other.Count == 1 ? Interest[0] + Other[0] : null;
    }

    /// <summary>Find filed columns that can fill a missing revenue period if their statements prove the total.</summary>
    /// <param name="proofs">What each issuer's filings prove, one per issuer.</param>
    /// <param name="isMissing">Whether the reader has no revenue for the period of this net interest income.</param>
    /// <param name="asOriginallyReported">Whether to consider a candidate printed before its period's standard facts arrived.</param>
    public static BankStatedCandidates Of(
        IEnumerable<BankSumProof> proofs,
        Func<FinancialFact, bool> isMissing,
        bool asOriginallyReported = false
    ) =>
        new([
            .. proofs
                .Where(proof => proof.Evidence != null)
                .SelectMany(proof =>
                    proof
                        .Evidence.Columns.Where(column => MayState(proof.Evidence, column))
                        .Select(column => new Candidate(
                            proof.Evidence,
                            column,
                            proof.Evidence.Facts(column, NetInterest)[0],
                            SupersededOn(proof, column)
                        ))
                )
                .Where(c =>
                    (c.SupersededOn is not { } day || asOriginallyReported && day > c.Column.Filed)
                    && isMissing(c.NetInterest)
                    && IsLabelledAsItsSpan(c)
                ),
        ]);

    public bool IsEmpty => _columns.Count == 0;

    public List<Guid> IssuerIds => [.. _columns.Select(c => c.Column.Period.IssuerId).Distinct()];

    /// <summary>The periods' last days with the days beside them, on which another filing can date the same period.</summary>
    public List<DateOnly> PeriodEnds =>
        [
            .. _columns
                .Select(c => c.Column.Period.End)
                .Distinct()
                .SelectMany(end => new[] { end.AddDays(-1), end, end.AddDays(1) })
                .Distinct(),
        ];

    public List<string> Accessions => [.. _columns.Select(c => c.Column.Accession).Distinct()];

    /// <summary>
    /// The columns that close on one of these figures: net interest income plus it is, to the last digit, the pre-tax
    /// income, costs and provision. That proves no label yet, but only such a column's statement is worth reading.
    /// </summary>
    /// <param name="totals">The issuers' consolidated flows under <see cref="BankStatedTotals.TotalTag"/>.</param>
    public BankStatedCandidates Closing(IEnumerable<FinancialFact> totals)
    {
        var byColumn = totals.Where(FiledBankRevenue.IsFiled).ToLookup(f => new Column(f));
        return new([
            .. _columns
                .Where(c =>
                    byColumn[c.Column].Select(f => f.Value).Distinct().ToList() is [var amount]
                    && c.Evidence.Amount(c.Column, AfterProvision)
                        + amount
                        - c.Evidence.Amount(c.Column, Costs)
                        == PretaxOf(c.Evidence, c.Column)
                )
                .Select(c => c with { Total = byColumn[c.Column].First(), Totals = byColumn }),
        ]);
    }

    /// <summary>The totals these filings' statements prove. A filing with no statement among them, or two, proves none.</summary>
    /// <param name="statements">
    /// The whole-company income statements of the columns' filings, parenthetical ones left out.
    /// </param>
    public BankStatedTotals Prove(IEnumerable<PublishedIncomeStatement> statements)
    {
        var published = statements
            .GroupBy(s => (s.EquityIssuerId, s.AccessionNumber))
            .Where(own => own.Count() == 1)
            .Select(own => own.Single())
            .Where(s => s.IsOfItsReport)
            .ToDictionary(
                s => (s.EquityIssuerId, s.AccessionNumber),
                s =>
                    (
                        Statement: s,
                        Columns: StatedNoninterestIncome.Read(s.Payload, s.Currency, s.Scale)
                    )
            );
        var proven = new List<BankStatedTotals.Proven>();
        foreach (var candidate in _columns.Where(c => c.Total != null))
        {
            if (
                !published.TryGetValue(
                    (candidate.Column.Period.IssuerId, candidate.Column.Accession),
                    out var own
                ) || !IsStatedBy(candidate, own.Statement, own.Columns)
            )
                continue;
            var sum = candidate.NetInterest.RestampedAsComputed(
                candidate.NetInterest.FiscalYear,
                candidate.NetInterest.FiscalPeriod
            );
            sum.FinancialConceptId = BankTopLine.ConceptId;
            sum.Value = candidate.NetInterest.Value + candidate.Total.Value;
            sum.DocumentId = own.Statement.Filing.DocumentId;
            sum.BankParts = new BankSumParts(candidate.NetInterest, candidate.Total, [], [])
            {
                IsStated = true,
            };
            if (sum.Value > 0m)
                proven.Add(new(sum, ContradictedOn(candidate, sum.Value)));
        }
        return proven.Count == 0 ? BankStatedTotals.None : new(proven);
    }

    // A periodic column with the bank lines needed to check the arithmetic and no standard noninterest fact.
    private static bool MayState(BankSumEvidence evidence, Column column)
    {
        return (
                column.Form == DocumentType.TenK
                || column.Form == DocumentType.TenQ && column.IsQuarter
            )
            && (column.IsQuarter || column.IsYear)
            && CurrencyUnits.IsCurrency(column.Period.Unit)
            && !evidence.GrossColumns.Contains(column)
            && evidence.Amount(column, NetInterest) is { } interest
            && evidence.Amount(column, AfterProvision) is { } after
            && evidence.Amount(column, Costs) != null
            && PretaxOf(evidence, column) != null
            && evidence.Facts(column, Provision).Exists(f => f.Value == interest - after)
            && !evidence.States(column, Noninterest);
    }

    // A standard noninterest fact or another bank proof can displace the fallback only from its own filing date.
    private static DateOnly? SupersededOn(BankSumProof proof, Column column) =>
        proof
            .Evidence.Columns.Where(other =>
                other.Period.IsSamePeriodAs(column.Period)
                && CanContest(other, column)
                && proof.Evidence.States(other, Noninterest)
            )
            .Select(other => (DateOnly?)other.Filed)
            .Concat(
                proof
                    .Sums.Concat(proof.Refused)
                    .Where(f =>
                        RevenuePeriod.Of(f).IsSamePeriodAs(column.Period)
                        && CanContest(new Column(f), column)
                    )
                    .Select(f => (DateOnly?)f.FiledDate)
            )
            .Min();

    // Domestic income is the company's where the filing states no foreign one; the arithmetic then has to hold on it.
    private static decimal? PretaxOf(BankSumEvidence evidence, Column column) =>
        evidence.States(column, ForeignPretax)
            ? null
            : evidence.Amount(column, [.. Pretax, DomesticPretax]);

    // The amount and the fiscal label must both be supported by the statement's filing date.
    // Use the same exact-span label as the split proof, since a comparative can borrow the report's current label.
    private static bool IsLabelledAsItsSpan(Candidate candidate)
    {
        var (fact, column, evidence) = (
            candidate.NetInterest,
            candidate.Column,
            candidate.Evidence
        );
        if (column.IsYear)
            return fact.FiscalPeriod == SecFiscalPeriod.FullYear;
        if (
            fact.FiscalYear <= 0
            || fact.FiscalPeriod is < SecFiscalPeriod.Q1 or > SecFiscalPeriod.Q4
        )
            return false;

        var versions = evidence
            .Columns.Where(c =>
                c.IsPeriodic && c.Period == column.Period && c.Filed <= column.Filed
            )
            .OrderByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ToList();
        return BankSplitQuarter.IdentifyQuarter(evidence, versions) is { } identified
            && evidence
                .Facts(identified, Tags)
                .Exists(f =>
                    (f.FiscalYear, f.FiscalPeriod) == (fact.FiscalYear, fact.FiscalPeriod)
                );
    }

    // The statement prints a length and a last day, never a first day: the filing's own facts give it, so they may
    // state only one period of that length and day.
    private static bool IsStatedBy(
        Candidate candidate,
        PublishedIncomeStatement statement,
        List<StatedNoninterestIncome.Column> columns
    )
    {
        var (evidence, column) = (candidate.Evidence, candidate.Column);
        var months = column.IsYear ? 12 : 3;
        return columns.Find(c => c.End == column.Period.End && c.Months == months) is { } stated
            && statement.Currency == column.Period.Unit
            && statement.Form == column.Form
            && statement.FiledDate == column.Filed
            && IsOfTheDocument(candidate.NetInterest)
            && IsOfTheDocument(candidate.Total)
            && (candidate.Total.FiscalYear, candidate.Total.FiscalPeriod)
                == (candidate.NetInterest.FiscalYear, candidate.NetInterest.FiscalPeriod)
            && evidence
                .Columns.Where(c => evidence.States(c, NetInterest))
                .Concat(candidate.Totals.Select(own => own.Key))
                .Where(c =>
                    c.Accession == column.Accession
                    && c.Period.Unit == column.Period.Unit
                    && c.Period.IssuerId == column.Period.IssuerId
                    && c.Period.End == column.Period.End
                    && c.IsYear == column.IsYear
                    && c.IsQuarter == column.IsQuarter
                )
                .All(c => c == column)
            && candidate.Total.Value == stated.Total
            && evidence.Amount(column, NetInterest) == stated.NetInterest
            && evidence.Amount(column, stated.ProvisionTag) == stated.Provision
            && evidence.Amount(column, AfterProvision) == stated.AfterProvision
            && evidence.Amount(column, Costs) == stated.Costs
            && evidence.Amount(column, stated.PretaxTag) == stated.Pretax;

        bool IsOfTheDocument(FinancialFact fact) =>
            fact.DocumentId == null || fact.DocumentId == statement.Filing.DocumentId;
    }

    /// <summary>
    /// The first day a filing contradicts the total of the period, or null. An amount moved between the two lines keeps
    /// the total (Banner's 10-K for 2020 moves 123 thousand of a quarter and keeps 147.300 million); any other
    /// amount, one line alone at an amount no agreeing filing states, or the period dated a day apart does not.
    /// </summary>
    private static DateOnly? ContradictedOn(Candidate candidate, decimal total)
    {
        var (evidence, column) = (candidate.Evidence, candidate.Column);
        var filings = evidence
            .Columns.Where(c => evidence.States(c, NetInterest))
            .Concat(evidence.GrossColumns)
            .Concat(candidate.Totals.Select(own => own.Key))
            .Where(c => c.Period.IsSamePeriodAs(column.Period) && CanContest(c, column))
            .Distinct()
            .Select(c => new PeriodFiling(
                c,
                Amounts(evidence.Facts(c, NetInterest)),
                Amounts(candidate.Totals[c])
            ))
            .ToList();
        var agreeing = filings.FindAll(f => f.Total == total);
        return filings
            .Where(f => !Agrees(f))
            .Select(f => (DateOnly?)f.Column.Filed)
            .Append(candidate.SupersededOn)
            .Min();

        bool Agrees(PeriodFiling filing)
        {
            if (
                filing.Column.Period != column.Period
                || evidence.GrossColumns.Contains(filing.Column)
            )
                return false;
            // What a filing says of one line alone is judged on what was filed by then.
            var known = agreeing.FindAll(f =>
                f.Column.Filed <= filing.Column.Filed || f.Column.Filed <= column.Filed
            );
            return (filing.Interest, filing.Other) switch
            {
                ([_], [_]) => filing.Total == total,
                ([var interest], []) => known.Exists(f => f.Interest[0] == interest),
                ([], [var other]) => known.Exists(f => f.Other[0] == other),
                _ => false,
            };
        }

        static List<decimal> Amounts(IEnumerable<FinancialFact> facts) =>
            [.. facts.Select(f => f.Value).Distinct()];
    }

    // A lower-priority filing can show what was known earlier, but it cannot supersede
    // the periodic statement that already proves the amount and its components.
    private static bool CanContest(Column other, Column own) =>
        other.Rank <= own.Rank || other.Filed < own.Filed;
}
