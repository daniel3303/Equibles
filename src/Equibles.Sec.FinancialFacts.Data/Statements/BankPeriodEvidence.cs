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
    private readonly BankSumEvidence _evidence;
    private readonly List<Column> _columns;
    private readonly HashSet<RevenuePeriod> _periods;

    private BankPeriodEvidence(BankSumEvidence evidence, List<Column> columns)
    {
        _evidence = evidence;
        _columns = columns;
        _periods = columns.Select(c => c.Period).ToHashSet();
    }

    /// <summary>
    /// Null where no year and quarter, and no two quarters, leave a day out between them, and no two quarters share
    /// one.
    /// </summary>
    internal static BankPeriodEvidence Of(BankSumEvidence evidence)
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
            ? new(evidence, columns)
            : null;
    }

    /// <summary>
    /// The same evidence without the filings made after <paramref name="day"/>, for a caller whose facts are not
    /// already read as of that day.
    /// </summary>
    public BankPeriodEvidence KnownOn(DateOnly day) =>
        new(_evidence, _columns.FindAll(c => c.Filed <= day));

    /// <summary>The lines behind a shown sum, or null where they are not on record or do not add up to it.</summary>
    internal BankSumReading Read(FinancialFact sum)
    {
        var reading = sum.WorkedOutFrom switch
        {
            null when FiledBankRevenue.IsFiled(sum) => Read(new Column(sum)),
            [var longer, var shorter] when Read(longer) is { } whole && Read(shorter) is { } part =>
                whole.Less(part),
            _ => null,
        };
        return reading?.Total == sum.Value ? reading : null;
    }

    private BankSumReading Read(Column column) =>
        _columns.Contains(column)
        && InterestOf(column) is { } interest
        && LineOf(column, Noninterest) is { } other
            ? new(interest, other, [column])
            : null;

    /// <summary>
    /// The newest filing of both lines for the exact period, which decides even where it cannot be read. Pass
    /// <paramref name="filedBy"/> to read them as filed by that day, where a filing had stated them by then.
    /// </summary>
    internal BankSumReading Newest(
        RevenuePeriod period,
        DateOnly? filedBy = null,
        IReadOnlyCollection<string> except = null
    ) =>
        Filings(period, filedBy).Find(c => except?.Contains(c.Accession) != true)
            is { Accession: not null } column
            ? Read(column)
            : null;

    internal bool IsStated(RevenuePeriod period) => Filings(period, null).Count > 0;

    private List<Column> Filings(RevenuePeriod period, DateOnly? filedBy)
    {
        var filings = _columns
            .Where(c => c.Period == period && StatesBoth(_evidence, c))
            .OrderByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ToList();
        var standing = filings.FindAll(c => c.Filed <= filedBy);
        return standing.Count > 0 ? standing : filings;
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
    /// Whether a filing at least as new as the reading's states either line of the period at another amount, on
    /// the reading's first day or on <paramref name="otherStart"/>. One that states a single line counts.
    /// </summary>
    internal bool IsContradicted(BankSumReading reading, DateOnly otherStart)
    {
        var own = reading.Columns[0];
        return _columns.Exists(c =>
            c.Filed >= own.Filed
            && (c.Period == own.Period || c.Period == own.Period with { Start = otherStart })
            && StatesOtherwise(c, reading)
        );
    }

    /// <summary>
    /// Whether nine months on record do not add up to the quarters, line by line, whatever first day a filing gives
    /// them. The newest by <paramref name="filedBy"/> decides, where one was filed by then, and none filed since may
    /// state either line otherwise. False where none is on record.
    /// </summary>
    internal bool DisagreesWithNineMonths(
        RevenuePeriod period,
        DateOnly filedBy,
        IReadOnlyList<BankSumReading> quarters
    )
    {
        var filings = _columns
            .Where(c =>
                c.Period == period with { Start = c.Period.Start }
                && c.Period.Days
                    is >= FiscalPeriodSpanDays.MinNineMonths
                        and <= FiscalPeriodSpanDays.MaxNineMonths
            )
            .OrderByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ToList();
        var whole = filings.FindAll(c => StatesBoth(_evidence, c));
        if (whole.Count == 0)
            return filings.Count > 0;
        var newest = whole.Find(c => c.Filed <= filedBy);
        if (newest.Accession == null)
            newest = whole[0];
        return Read(newest) is not { } nineMonths
            || !nineMonths.IsSumOf(quarters)
            || filings.Exists(c => c.Filed >= newest.Filed && StatesOtherwise(c, nineMonths));
    }

    private bool StatesOtherwise(Column column, BankSumReading reading) =>
        StatesInterest(_evidence, column) && InterestOf(column)?.Value != reading.Interest.Value
        || _evidence.States(column, Noninterest)
            && _evidence.Amount(column, Noninterest) != reading.Noninterest.Value;

    /// <summary>
    /// Whether each line of the year is on the basis of the periods taken from it. A filing that recast the year
    /// counts whichever of the two first days it gives.
    /// </summary>
    internal bool IsOneVintage(BankSumReading year, IReadOnlyCollection<BankSumReading> subtracted)
    {
        return Holds(InterestOf) && Holds(column => LineOf(column, Noninterest));

        bool Holds(Func<Column, BankLineReading> line)
        {
            var periods = subtracted.SelectMany(reading => reading.Columns).ToList();
            var own = VersionOf(year.Columns[0], line);
            return own != null
                && periods.ConvertAll(column => VersionOf(column, line)) is var taken
                && taken.TrueForAll(version => version != null)
                && !FilingVintage.Refuses(
                    own,
                    taken,
                    _columns
                        .Where(c =>
                            (c.Period.IssuerId, c.Period.Unit)
                            == (year.Columns[0].Period.IssuerId, year.Columns[0].Period.Unit)
                        )
                        .Select(c => VersionOf(c, line))
                        .OfType<BankLineVersion>()
                        .ToList()
                );
        }
    }

    private BankLineVersion VersionOf(Column column, Func<Column, BankLineReading> line) =>
        line(column) is { } read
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

    /// <summary>Every filing's sum of the period on either first day.</summary>
    internal IEnumerable<FinancialFact> Sums(RevenuePeriod period, DateOnly otherStart) =>
        _columns
            .Where(c =>
                (c.Period == period || c.Period == period with { Start = otherStart })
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
