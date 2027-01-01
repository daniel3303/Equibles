using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A bank's fourth quarter where the dates of its year and first three quarters leave exactly one day out, or count
/// one twice where the second or third quarter starts. The day is never let pass: a filing has to state the same two
/// lines, each at the same amount, on dates that do neither. Which filing speaks for a period is settled before any
/// amount is compared, so one that merely happens to match proves nothing.
/// </summary>
internal sealed class BankPeriodProof(
    FinancialFact year,
    IReadOnlyList<FinancialFact> quarters,
    IReadOnlyCollection<FinancialFact> stated,
    BankPeriodEvidence evidence,
    IReadOnlyCollection<FinancialFact> removed,
    ComparableRevenueTotals totals
)
{
    private readonly BankSumReading _year = evidence.Read(year, year);
    private readonly List<BankSumReading> _quarters =
    [
        .. quarters.Select(quarter => evidence.Read(quarter, year)),
    ];

    public static FourthQuarterReading Read(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        IReadOnlyCollection<FinancialFact> stated,
        BankPeriodEvidence evidence,
        IReadOnlyCollection<FinancialFact> removed,
        ComparableRevenueTotals totals
    )
    {
        if (
            evidence == null
            || year == null
            || quarters is not { Count: 3 }
            || !quarters.Prepend(year).All(IsFiledSum)
            || quarters.Any(q =>
                q.EquityIssuerId != year.EquityIssuerId
                || q.Unit != year.Unit
                || !StatementQuarterDerivation.OneBasis(q, year)
            )
            || SlipOf(year, quarters) is not (var slipped, var days)
        )
            return null;

        var proof = new BankPeriodProof(
            year,
            quarters,
            KnownThen(stated),
            evidence,
            KnownThen(removed),
            totals
        );
        if (
            !evidence.Reconciles(proof._year)
            || proof._quarters.Contains(null)
            || evidence.IsContradicted(proof._year)
        )
            return null;
        if (slipped == 0)
            return proof.AlignYear();
        // Nine months say only that the three quarters add up. They never prove a quarter that starts a day early, nor
        // one that another report states on its exact dates, whatever that report fails to prove.
        return days < 0 || evidence.IsStated(proof.Exact(slipped, days), proof.ReportOf(slipped))
            ? proof.AlignQuarter(slipped, days)
            : proof.CoverNineMonths(slipped);

        IReadOnlyCollection<FinancialFact> KnownThen(IReadOnlyCollection<FinancialFact> facts) =>
            evidence.KnownBy is { } day
                ? facts?.Where(fact => fact.FiledDate <= day).ToList()
                : facts;
    }

    // A sum of two lines, not a total read off a statement and not one worked out on another day's figures.
    private static bool IsFiledSum(FinancialFact fact) =>
        fact.FinancialConceptId == BankTopLine.ConceptId
        && fact.PeriodType == FactPeriodType.Duration
        && fact.DimensionsKey == ""
        && !fact.AsFirstFiled
        && !BankStatedTotals.IsStated(fact)
        && !BankSumProof.IsVerifiedNegativeRevenue(fact)
        && CurrencyUnits.IsCurrency(fact.Unit);

    // The one quarter that starts two days after the period before it ends, or, for the first, a day after the
    // year starts; or the one second or third quarter that starts on the day the one before it ends. Null for any
    // other set of dates.
    private static (int Quarter, int Days)? SlipOf(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters
    )
    {
        SecFiscalPeriod[] order = [SecFiscalPeriod.Q1, SecFiscalPeriod.Q2, SecFiscalPeriod.Q3];
        (int Quarter, int Days)? slip = null;
        var expected = year.PeriodStart;
        for (var index = 0; index < quarters.Count; index++)
        {
            var quarter = quarters[index];
            var left = quarter.PeriodStart.DayNumber - expected.DayNumber;
            if (
                quarter.FiscalPeriod != order[index]
                || Days(quarter.PeriodStart, quarter.PeriodEnd)
                    is < FiscalPeriodSpanDays.MinQuarter
                        or > FiscalPeriodSpanDays.MaxQuarter
                || left is not (0 or 1) && (left != -1 || index == 0)
                || left != 0 && slip != null
            )
                return null;
            if (left != 0)
                slip = (index, left);
            expected = quarter.PeriodEnd.AddDays(1);
        }
        return
            year.FiscalPeriod == SecFiscalPeriod.FullYear
            && Days(year.PeriodStart, year.PeriodEnd)
                is >= FiscalPeriodSpanDays.MinAnnual
                    and <= FiscalPeriodSpanDays.MaxAnnual
            && Days(expected, year.PeriodEnd)
                is >= FiscalPeriodSpanDays.MinQuarter
                    and <= FiscalPeriodSpanDays.MaxQuarter
            ? slip
            : null;
    }

    // The newest other report of the year from the first quarter's own first day has to state the shown year's lines.
    // The quarters have to be of one vintage with that report and with the shown one.
    private FourthQuarterReading AlignYear()
    {
        var aligned = evidence.Newest(
            RevenuePeriod.Of(year) with
            {
                Start = quarters[0].PeriodStart,
            },
            SecFiscalPeriod.FullYear,
            year,
            _year.Columns[0].Accession
        );
        if (
            !evidence.Reconciles(aligned)
            || !aligned.StatesSameLines(_year)
            || evidence.IsContradicted(aligned)
            || !StandWith(aligned, _quarters)
            || !StandWith(_year, _quarters)
            || !AgreesWithNineMonths(_quarters, out var nineMonths)
        )
            return null;
        return Proven(
            BankPeriodMatchKind.AlignedYear,
            year,
            aligned,
            [year, .. quarters],
            nineMonths
        );
    }

    // The newest other report of the quarter from its exact first day has to state the shown quarter's lines. It is
    // the one subtracted, so the nine months are weighed against its figures.
    private FourthQuarterReading AlignQuarter(int slipped, int days)
    {
        var shown = quarters[slipped];
        var aligned = evidence.Newest(
            Exact(slipped, days),
            shown.FiscalPeriod,
            year,
            ReportOf(slipped)
        );
        if (
            days < 0 && !evidence.Reconciles(_quarters[slipped])
            || !evidence.Reconciles(aligned)
            || !aligned.StatesSameLines(_quarters[slipped])
            || evidence.IsContradicted(aligned)
        )
            return null;
        List<BankSumReading> exact =
        [
            .. _quarters.Select((quarter, index) => index == slipped ? aligned : quarter),
        ];
        if (
            !StandWith(_year, exact)
            || !StandWith(_year, _quarters)
            || !AgreesWithNineMonths(exact, out var nineMonths)
        )
            return null;
        return Proven(
            BankPeriodMatchKind.AlignedQuarter,
            shown,
            aligned,
            [
                year,
                .. quarters.Select(
                    (quarter, index) => index == slipped ? evidence.SumOf(aligned) : quarter
                ),
            ],
            nineMonths
        );
    }

    // Nine months from the year's first day that another report than the misdated quarter's states hold the day the
    // quarters leave out, where each line of the three quarters adds up to them. The year is then less those months.
    // They add up as well where an amount only moved between a quarter's lines, so no filing may ever have stated the
    // quarter's lines otherwise, whatever its dates.
    private FourthQuarterReading CoverNineMonths(int gap)
    {
        var covering = evidence.Newest(
            RevenuePeriod.Of(year) with
            {
                End = quarters[2].PeriodEnd,
            },
            SecFiscalPeriod.Q3,
            year,
            ReportOf(gap),
            year.FiledDate
        );
        if (
            !evidence.Reconciles(covering)
            || !covering.IsSumOf(_quarters)
            || evidence.IsContradicted(covering)
            || evidence.IsContradicted(_quarters[gap], ever: true)
            || !StandWith(_year, [.. _quarters, covering])
            || !AgreesWithNineMonths(_quarters, out var nineMonths)
        )
            return null;
        return Proven(
            BankPeriodMatchKind.NineMonths,
            quarters[gap],
            covering,
            [year, evidence.SumOf(covering)],
            nineMonths
        );
    }

    private RevenuePeriod Exact(int slipped, int days) =>
        RevenuePeriod.Of(quarters[slipped]) with
        {
            Start = quarters[slipped].PeriodStart.AddDays(-days),
        };

    private string ReportOf(int quarter) => _quarters[quarter].Columns[0].Accession;

    // One unit is a disagreement too unless the figures subtracted and the nine months state the precision that
    // explains it.
    private bool AgreesWithNineMonths(
        IReadOnlyList<BankSumReading> subtracted,
        out BankSumReading nineMonths
    ) => evidence.AgreesWithNineMonths(quarters[2].PeriodEnd, year, subtracted, out nineMonths);

    // Both the sums and each line by itself have to be of one filing vintage with the year. The versions of one
    // period are brought under one first day only here, so that a recast filed under the other day is not missed.
    private bool StandWith(BankSumReading whole, IReadOnlyCollection<BankSumReading> parts)
    {
        if (!evidence.IsOneVintage(whole, parts))
            return false;
        var shown = OnFirstDay(
            evidence.SumOf(whole).Restamped(year.FiscalYear, SecFiscalPeriod.FullYear)
        );
        var inner = quarters.Select(OnFirstDay).ToList();
        List<FinancialFact> versions =
        [
            .. stated.Select(fact =>
                fact.FinancialConceptId == BankTopLine.ConceptId ? OnFirstDay(fact) : fact
            ),
            .. evidence.Sums(RevenuePeriod.Of(year)).Select(OnFirstDay),
            .. inner,
            shown,
        ];
        return FourthQuarterProof.Read(shown, inner, versions, null, null, removed, totals)
            is { ConfirmedNineMonths: null };
    }

    private FinancialFact OnFirstDay(FinancialFact fact)
    {
        var start = evidence.FirstDay(RevenuePeriod.Of(fact));
        if (start == fact.PeriodStart)
            return fact;
        var copy = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
        copy.PeriodStart = start;
        return copy;
    }

    private FourthQuarterReading Proven(
        BankPeriodMatchKind kind,
        FinancialFact selected,
        BankSumReading aligned,
        IReadOnlyList<FinancialFact> sources,
        BankSumReading nineMonths
    )
    {
        var fact = evidence.SumOf(aligned);
        // One currency is not one scale: a filing can state thousands as whole dollars.
        if (
            totals?.Comparable([fact, .. quarters, .. sources]) == false
            || FirstFiledFourthQuarter.BreaksScale(
                Math.Abs(sources[0].Value - sources.Skip(1).Sum(f => f.Value)),
                quarters.Max(q => Math.Abs(q.Value))
            )
        )
            return null;
        return new FourthQuarterReading(year)
        {
            BankPeriods = new BankPeriodMatch(
                kind,
                selected,
                fact,
                [
                    .. _quarters
                        .Prepend(_year)
                        .Append(aligned)
                        .Append(nineMonths)
                        .OfType<BankSumReading>()
                        .SelectMany(evidence.EvidenceOf)
                        .Distinct(ReferenceEqualityComparer.Instance)
                        .Cast<FinancialFact>(),
                ]
            ),
            Sources = sources,
        };
    }

    private static int Days(DateOnly start, DateOnly end) => end.DayNumber - start.DayNumber;
}
