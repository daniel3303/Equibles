using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The two lines of a bank's sum in every periodic filing, for a bank whose filings date adjoining periods a day
/// apart: a later annual report starts the year on December 31 where its quarters start on January 1, or a later
/// quarterly report starts the second quarter on March 31, the day the first one ends. It lets a reader prove that
/// such dates name one period (<see cref="FourthQuarterProof.ReadBankPeriods"/>), and never treats a day as nothing.
/// </summary>
public sealed class BankPeriodEvidence
{
    // An annual report compares with the two years before it, and can stamp them with its own year.
    private const int MaxLaterStampYears = 2;

    private static readonly string[] Lines =
    [
        NetInterest,
        Noninterest,
        GrossInterest,
        InterestExpense,
        AfterProvision,
        .. Provision,
    ];

    private readonly BankSumEvidence _evidence;
    private readonly List<Column> _columns;
    private readonly HashSet<RevenuePeriod> _periods;
    private readonly Func<DateOnly, BankPeriodEvidence> _asOf;

    private BankPeriodEvidence(
        BankSumEvidence evidence,
        List<Column> columns,
        Func<DateOnly, BankPeriodEvidence> asOf,
        DateOnly? knownBy = null
    )
    {
        _evidence = evidence;
        _columns = columns;
        _periods = columns.Select(c => c.Period).ToHashSet();
        _asOf = asOf;
        KnownBy = knownBy;
    }

    /// <summary>The day a caller narrowed the evidence to; null where it holds every filing it was read from.</summary>
    internal DateOnly? KnownBy { get; }

    /// <summary>
    /// Null where no year and quarter, and no two quarters, leave a day out between them, and no two quarters share
    /// one. <paramref name="asOf"/> reads the filings again as they stood on a day: a later one can show what an
    /// earlier one's tag holds, so leaving its column out is not enough.
    /// </summary>
    internal static BankPeriodEvidence Of(
        BankSumEvidence evidence,
        Func<DateOnly, BankPeriodEvidence> asOf
    )
    {
        var columns = evidence
            .Columns.Where(c =>
                c.IsPeriodic
                && c.Filed >= c.Period.End
                && CurrencyUnits.IsCurrency(c.Period.Unit)
                && (StatesInterest(evidence, c) || evidence.States(c, Noninterest))
            )
            .ToList();
        var spans = columns.Where(c => StatesBoth(evidence, c)).ToList();
        var next = spans
            .Where(c => c.IsQuarter)
            .Select(c => (c.Period.IssuerId, c.Period.Unit, Start: c.Period.End.AddDays(1)))
            .ToHashSet();
        var due = spans
            .Where(c => c.IsYear)
            .Select(c => (c.Period.IssuerId, c.Period.Unit, Start: c.Period.Start))
            .Concat(next)
            .ToHashSet();
        return spans.Exists(c =>
            c.IsQuarter
            && (
                due.Contains((c.Period.IssuerId, c.Period.Unit, c.Period.Start.AddDays(-1)))
                || next.Contains((c.Period.IssuerId, c.Period.Unit, c.Period.Start.AddDays(1)))
            )
        )
            ? new(evidence, columns, asOf)
            : null;
    }

    /// <summary>
    /// The same evidence as it stood on <paramref name="day"/>, for a caller whose facts are not already read as of
    /// that day. A day after one asked for before changes nothing.
    /// </summary>
    public BankPeriodEvidence KnownOn(DateOnly day)
    {
        if (KnownBy <= day)
            return this;
        var then = _asOf(day);
        return new(then?._evidence ?? _evidence, then?._columns ?? [], _asOf, day);
    }

    /// <summary>
    /// The lines behind a sum shown for the year, or null where they are not on record, do not belong together or do
    /// not add up to it.
    /// </summary>
    internal BankSumReading Read(FinancialFact sum, FinancialFact year)
    {
        var reading = sum.WorkedOutFrom switch
        {
            null
                when FiledBankRevenue.IsFiled(sum)
                    && Read(new Column(sum)) is { } filed
                    && Belongs(filed.Columns[0], sum.FiscalPeriod, year) => filed,
            [var longer, var shorter]
                when Read(longer, year) is { } whole && Read(shorter, year) is { } part =>
                whole.Less(part),
            _ => null,
        };
        return reading?.Total == sum.Value ? reading : null;
    }

    private BankSumReading Read(Column column) =>
        _columns.Contains(column)
        && IsCoherent(column)
        && InterestOf(column) is { } interest
        && LineOf(column, Noninterest) is { } other
            ? new(interest, other, [column])
            : null;

    /// <summary>
    /// The newest filing of both lines for the exact period, other than the report
    /// <paramref name="exceptAccession"/>, which decides even where it cannot be read. One stamped as another period
    /// or on another accounting basis than the year states another figure and is passed over.
    /// </summary>
    internal BankSumReading Newest(
        RevenuePeriod period,
        SecFiscalPeriod label,
        FinancialFact year,
        string exceptAccession,
        DateOnly? filedBy = null
    )
    {
        var filings = _columns
            .Where(c =>
                c.Period == period
                && c.Accession != exceptAccession
                && StatesBoth(_evidence, c)
                && (!IsCoherent(c) || Belongs(c, label, year))
            )
            .OrderByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ToList();
        var standing = filings.FindAll(c => c.Filed <= filedBy);
        return (standing.Count > 0 ? standing : filings) is [var newest, ..] ? Read(newest) : null;
    }

    /// <summary>Whether another report than <paramref name="exceptAccession"/> states a line for the exact period.</summary>
    internal bool IsStated(RevenuePeriod period, string exceptAccession) =>
        _columns.Exists(c => c.Period == period && c.Accession != exceptAccession);

    // Whether one report's facts for the span are one statement of it: one amount a line, one fiscal stamp, one
    // document and one accounting basis.
    private bool IsCoherent(Column column)
    {
        var facts = FactsOf(column);
        return Lines.All(line => HoldsOneAmount(_evidence.Facts(column, line)))
            && HoldsOneAmount(_evidence.RawNetInterest.GetValueOrDefault(column) ?? [])
            && facts.DistinctBy(f => (f.FiscalYear, f.FiscalPeriod)).Count() == 1
            && facts.Select(f => f.DocumentId).OfType<Guid>().Distinct().Count() <= 1
            && facts.TrueForAll(f => StatementQuarterDerivation.OneBasis(f, facts[0]));

        static bool HoldsOneAmount(List<FinancialFact> line) =>
            line.TrueForAll(f => f.Value == line[0].Value);
    }

    private List<FinancialFact> FactsOf(Column column) =>
        [
            .. _evidence.Facts(column, Lines),
            .. _evidence.RawNetInterest.GetValueOrDefault(column) ?? [],
        ];

    // Whether the span is stamped as that period of the year, on the year's basis. A comparative can carry the later
    // report's own year, and an annual report can stamp a quarter in its notes as the whole year.
    private bool Belongs(Column column, SecFiscalPeriod period, FinancialFact year)
    {
        var fact = FactsOf(column)[0];
        var later = fact.FiscalYear - year.FiscalYear;
        return StatementQuarterDerivation.OneBasis(fact, year)
            && later is >= 0 and <= MaxLaterStampYears
            && (later == 0 || column.Filed > year.PeriodEnd)
            && (
                fact.FiscalPeriod == period
                || fact.FiscalPeriod == SecFiscalPeriod.FullYear
                    && FinancialFactSourcePriority.IsAnnualPeriodicForm(column.Form)
            );
    }

    /// <summary>
    /// Whether the one filing behind the reading proves its net interest income by its own arithmetic: interest
    /// income less interest expense, or the line after provision plus the one provision it states. No route it
    /// states may disagree. Interest income tagged as net needs the whole proof of it
    /// (<see cref="ProvenGrossColumn.CanDerive"/>).
    /// </summary>
    internal bool Reconciles(BankSumReading reading)
    {
        if (reading?.Columns is not [var column])
            return false;
        if (_evidence.ProvenGross.TryGetValue(column, out var gross))
            return gross.CanDerive;

        var net = reading.Interest.Value;
        var before =
            _evidence.Amount(column, GrossInterest) - _evidence.Amount(column, InterestExpense);
        if (before != null && before != net)
            return false;
        if (!_evidence.States(column, AfterProvision) || !_evidence.States(column, Provision))
            return before != null;
        return _evidence.Amount(column, AfterProvision) is { } after
            && _evidence.Facts(column, Provision).Exists(f => after + f.Value == net)
            && (before != null || _evidence.Amount(column, Provision) != null);
    }

    /// <summary>
    /// Whether a filing at least as new as the reading's states either line of the period otherwise, on whichever of
    /// the days a filing can set it apart by. One that states a single line counts, and so does one that cannot be
    /// read.
    /// </summary>
    /// <param name="ever">Whether a filing before the reading's counts too.</param>
    internal bool IsContradicted(BankSumReading reading, bool ever = false)
    {
        var own = reading.Columns[0];
        return _columns.Exists(c =>
            (ever || c.Filed >= own.Filed)
            && c.Period.IsSamePeriodAs(own.Period)
            && StatesOtherwise(c, reading)
        );
    }

    private bool StatesOtherwise(Column column, BankSumReading reading) =>
        StatesInterest(_evidence, column) && AmountOf(column, true) != reading.Interest.Value
        || _evidence.States(column, Noninterest)
            && AmountOf(column, false) != reading.Noninterest.Value;

    /// <summary>
    /// Whether the nine months on record add up to the quarters, line by line, whatever first day a filing gives
    /// them. The newest whole filing by the year's own decides, else the first one that no filing since contradicts;
    /// <paramref name="nineMonths"/> is that filing, a part of the proof. True without it where none is on record,
    /// and false where only a single line is.
    /// </summary>
    internal bool AgreesWithNineMonths(
        DateOnly end,
        FinancialFact year,
        IReadOnlyList<BankSumReading> quarters,
        out BankSumReading nineMonths
    )
    {
        nineMonths = null;
        var filings = _columns
            .Where(c =>
                c.Period == RevenuePeriod.Of(year) with { Start = c.Period.Start, End = end }
                && c.Period.Days
                    is >= FiscalPeriodSpanDays.MinNineMonths
                        and <= FiscalPeriodSpanDays.MaxNineMonths
            )
            .OrderByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ToList();
        if (filings.Count == 0)
            return true;

        var whole = filings
            .Where(c => Belongs(c, SecFiscalPeriod.Q3, year))
            .Select(Read)
            .OfType<BankSumReading>()
            .ToList();
        var standing = whole.Find(reading => reading.Columns[0].Filed <= year.FiledDate);
        nineMonths = standing == null ? whole.FindLast(Settles)
            : Settles(standing) ? standing
            : null;
        return nineMonths != null;

        bool Settles(BankSumReading reading) =>
            reading.IsSumOf(quarters)
            && !filings.Exists(c =>
                c.Filed >= reading.Columns[0].Filed && StatesOtherwise(c, reading)
            );
    }

    /// <summary>
    /// Whether each line of the periods taken from the year is the one that stood when the year was filed, and on
    /// its basis. An unchanged total hides a revision that moves an amount between the lines, and a filing that
    /// recast the year counts whichever first day it gives.
    /// </summary>
    internal bool IsOneVintage(BankSumReading year, IReadOnlyCollection<BankSumReading> subtracted)
    {
        var own = year.Columns[0];
        var taken = subtracted.SelectMany(reading => reading.Columns).ToList();
        var filings = _columns.FindAll(c =>
            (c.Period.IssuerId, c.Period.Unit) == (own.Period.IssuerId, own.Period.Unit)
        );
        return Holds(true) && Holds(false);

        bool Holds(bool interest)
        {
            var stated = taken.ConvertAll(period =>
                filings.FindAll(c =>
                    c.Period.IsSamePeriodAs(period.Period)
                    && (
                        interest
                            ? StatesInterest(_evidence, c)
                            : _evidence.States(c, Noninterest)
                    )
                )
            );
            // As FourthQuarterProof reads the sums: all as filed with the year when each had a version by then,
            // otherwise all latest.
            var asFiled = stated.TrueForAll(versions => versions.Exists(c => c.Filed <= own.Filed));
            for (var index = 0; index < taken.Count; index++)
            {
                var versions = asFiled
                    ? stated[index].FindAll(c => c.Filed <= own.Filed)
                    : stated[index];
                var newest = versions.Max(c => c.Filed);
                if (
                    versions.Exists(c =>
                        c.Filed == newest
                        && AmountOf(c, interest) != AmountOf(taken[index], interest)
                    )
                )
                    return false;
            }
            return VersionOf(own, interest) is { } whole
                && taken.ConvertAll(c => VersionOf(c, interest)) is var parts
                && !parts.Contains(null)
                && !FilingVintage.Refuses(
                    whole,
                    parts,
                    filings
                        .Select(c => VersionOf(c, interest))
                        .OfType<BankLineVersion>()
                        .ToList()
                );
        }
    }

    // What a filing says a line is, to compare it with another's; null where it does not say one thing. Interest
    // income tagged as net compares by what the filings prove it leaves, though it can supply no figure.
    private decimal? AmountOf(Column column, bool interest)
    {
        if (!IsCoherent(column))
            return null;
        if (!interest)
            return _evidence.Amount(column, Noninterest);
        if (_evidence.ProvenGross.TryGetValue(column, out var own))
            return own.ReconciledNet;
        if (_evidence.GrossInterestPartitions.ContainsKey(column))
            return BankGrossInterestPartition.TaggedQuarter(_evidence, column)?.Net;
        if (_evidence.DisprovedBy.TryGetValue(column, out var proofs))
            return proofs.All(proof => proof.ReconciledNet == proofs[0].ReconciledNet)
                ? proofs[0].ReconciledNet
                : null;
        return _evidence.Amount(column, NetInterest);
    }

    private BankLineVersion VersionOf(Column column, bool interest) =>
        IsCoherent(column)
        && (interest ? InterestOf(column) : LineOf(column, Noninterest)) is { } read
            ? new(
                FirstDay(column.Period),
                column.Period.End,
                read.Value,
                column.Filed,
                column.Rank,
                column.Accession
            )
            : null;

    /// <summary>
    /// One first day for a period that filings start a day apart, the later one. It only brings the versions of a
    /// period together, so that a recast is seen whichever day it is filed under.
    /// </summary>
    internal DateOnly FirstDay(RevenuePeriod period)
    {
        var next = period with { Start = period.Start.AddDays(1) };
        return _periods.Contains(next) ? next.Start : period.Start;
    }

    /// <summary>Every filing's sum of the period, on whichever of the days a filing can start it by.</summary>
    internal IEnumerable<FinancialFact> Sums(RevenuePeriod period) =>
        _columns
            .Where(c =>
                c.Period.End == period.End
                && c.Period.IsSamePeriodAs(period)
                && StatesBoth(_evidence, c)
            )
            .Select(Read)
            .OfType<BankSumReading>()
            .Select(SumOf);

    /// <summary>The bank sum one filing states, dated and sourced as it is.</summary>
    internal FinancialFact SumOf(BankSumReading reading)
    {
        var column = reading.Columns[0];
        var interest = reading.Interest.Facts[0];
        var other = reading.Noninterest.Facts[0];
        var sum = interest.RestampedAsComputed(interest.FiscalYear, interest.FiscalPeriod);
        sum.FinancialConceptId = BankTopLine.ConceptId;
        sum.Value = reading.Total;
        sum.Decimals = null;
        // Net interest income read out of interest income is no filed part of the sum.
        if (!_evidence.GrossColumns.Contains(column))
            BankTopLine.SetParts(sum, interest, other);
        if (interest.DocumentId != other.DocumentId)
            sum.DocumentId = null;
        return sum;
    }

    /// <summary>The filed figures behind a reading, with those that reconcile its net interest income.</summary>
    internal IEnumerable<FinancialFact> EvidenceOf(BankSumReading reading) =>
        reading
            .Columns.SelectMany(column =>
                _evidence.Facts(
                    column,
                    [GrossInterest, InterestExpense, AfterProvision, .. Provision]
                )
            )
            .Concat(reading.Interest.Facts)
            .Concat(reading.Noninterest.Facts);

    private static bool StatesInterest(BankSumEvidence evidence, Column column) =>
        evidence.RawNetInterest.ContainsKey(column);

    private static bool StatesBoth(BankSumEvidence evidence, Column column) =>
        StatesInterest(evidence, column) && evidence.States(column, Noninterest);

    // Interest income tagged as net reads as what its own filing's arithmetic leaves of it; a filing that only
    // repeats such a figure proves nothing.
    private BankLineReading InterestOf(Column column)
    {
        if (!_evidence.GrossColumns.Contains(column))
            return LineOf(column, NetInterest);
        return
            _evidence.ProvenGross.ContainsKey(column)
            && LineOf(column, GrossInterest) is { } gross
            && LineOf(column, InterestExpense) is { } expense
            ? gross.Less(expense)
            : null;
    }

    private BankLineReading LineOf(Column column, string tag)
    {
        if (_evidence.Amount(column, tag) is not { } amount)
            return null;
        var facts = _evidence.Facts(column, tag);
        var halves = facts.ConvertAll(HalfUnit);
        return new(amount, halves.Contains(null) ? null : halves.Max(), facts);
    }

    // A copy that holds another amount than its filed figure has no stated precision of its own.
    private static decimal? HalfUnit(FinancialFact fact) =>
        fact.Decimals != null && fact.Unmodified(_ => false) != null
            ? CostSign.HalfUnit(fact.Value, fact.Decimals)
            : null;
}
