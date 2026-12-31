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
    private readonly BankSumReading _year = evidence.Read(year);
    private readonly List<BankSumReading> _quarters = [.. quarters.Select(evidence.Read)];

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

        var proof = new BankPeriodProof(year, quarters, stated, evidence, removed, totals);
        if (
            !evidence.Reconciles(proof._year)
            || proof._quarters.Contains(null)
            || evidence.IsContradicted(proof._year, year.PeriodStart)
        )
            return null;
        return days < 0 ? proof.AlignEarlyQuarter(slipped)
            : slipped == 0 ? proof.AlignYear()
            : proof.AlignQuarter(slipped) ?? proof.CoverNineMonths(slipped);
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

    // The newest filing of the year from the first quarter's own first day has to state the shown year's lines. The
    // quarters have to be on the basis of that filing and of the shown one.
    private FourthQuarterReading AlignYear()
    {
        var start = quarters[0].PeriodStart;
        var aligned = evidence.Newest(RevenuePeriod.Of(year) with { Start = start });
        if (
            !evidence.Reconciles(aligned)
            || !aligned.StatesSameLines(_year)
            || evidence.IsContradicted(aligned, year.PeriodStart)
            || !StandWith(aligned, _quarters)
            || !StandWith(_year, _quarters)
            || !AgreesWithNineMonths(start)
        )
            return null;
        return Proven(BankPeriodMatchKind.AlignedYear, year, aligned, [year, .. quarters]);
    }

    // The newest filing of the quarter from its exact first day has to state the shown quarter's lines.
    private FourthQuarterReading AlignQuarter(int gap)
    {
        var shown = quarters[gap];
        var aligned = evidence.Newest(
            RevenuePeriod.Of(shown) with
            {
                Start = shown.PeriodStart.AddDays(-1),
            }
        );
        if (
            !evidence.Reconciles(aligned)
            || !aligned.StatesSameLines(_quarters[gap])
            || evidence.IsContradicted(aligned, shown.PeriodStart)
            || !StandWith(_year, [.. _quarters.Select((q, i) => i == gap ? aligned : q)])
            || !StandWith(_year, _quarters)
            || !AgreesWithNineMonths(year.PeriodStart)
        )
            return null;
        return Proven(
            BankPeriodMatchKind.AlignedQuarter,
            shown,
            aligned,
            [year, .. quarters.Select((q, i) => i == gap ? evidence.SumOf(aligned) : q)]
        );
    }

    // The same for a quarter that starts on the day the one before it ends. The exact quarter has to come from
    // another report, both have to reconcile, and any nine months on record have to agree whatever first day they
    // carry. Nothing else proves this quarter: nine months say only that the three add up.
    private FourthQuarterReading AlignEarlyQuarter(int early)
    {
        var shown = quarters[early];
        var aligned = evidence.Newest(
            RevenuePeriod.Of(shown) with
            {
                Start = shown.PeriodStart.AddDays(1),
            }
        );
        if (
            !evidence.Reconciles(_quarters[early])
            || !evidence.Reconciles(aligned)
            || aligned.Columns[0].Accession == _quarters[early].Columns[0].Accession
            || !evidence
                .EvidenceOf(aligned)
                .All(fact => StatementQuarterDerivation.OneBasis(fact, year))
            || !aligned.StatesSameLines(_quarters[early])
            || evidence.IsContradicted(aligned, shown.PeriodStart)
            || !StandWith(_year, [.. _quarters.Select((q, i) => i == early ? aligned : q)])
            || !StandWith(_year, _quarters)
            || evidence.DisagreesWithNineMonths(
                NineMonths(year.PeriodStart),
                year.FiledDate,
                _quarters
            )
        )
            return null;
        return Proven(
            BankPeriodMatchKind.AlignedQuarter,
            shown,
            aligned,
            [year, .. quarters.Select((q, i) => i == early ? evidence.SumOf(aligned) : q)]
        );
    }

    // Nine months from the year's first day that another report than the misdated quarter's states hold the day the
    // quarters leave out, where each line of the three quarters adds up to them. The year is then less those months.
    private FourthQuarterReading CoverNineMonths(int gap)
    {
        var shown = quarters[gap];
        var nineMonths = evidence.Newest(
            NineMonths(year.PeriodStart),
            year.FiledDate,
            _quarters[gap].Columns.Select(c => c.Accession).ToList()
        );
        if (
            !evidence.Reconciles(nineMonths)
            || !nineMonths.IsSumOf(_quarters)
            || evidence.IsContradicted(nineMonths, year.PeriodStart.AddDays(1))
            || evidence.IsContradicted(_quarters[gap], shown.PeriodStart.AddDays(-1))
            || !StandWith(_year, [.. _quarters, nineMonths])
        )
            return null;
        return Proven(
            BankPeriodMatchKind.NineMonths,
            shown,
            nineMonths,
            [year, evidence.SumOf(nineMonths)]
        );
    }

    private RevenuePeriod NineMonths(DateOnly start) =>
        RevenuePeriod.Of(year) with
        {
            Start = start,
            End = quarters[2].PeriodEnd,
        };

    // Nine months on record as the year was filed must not disagree with the three quarters, line by line. One
    // unit is a disagreement too unless the filings state the precision that explains it.
    private bool AgreesWithNineMonths(DateOnly start)
    {
        var period = NineMonths(start);
        return !evidence.IsStated(period)
            || evidence.Newest(period, year.FiledDate) is { } nineMonths
                && nineMonths.IsSumOf(_quarters)
                && !evidence.IsContradicted(nineMonths, start);
    }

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
            .. evidence
                .Sums(RevenuePeriod.Of(year), quarters[0].PeriodStart)
                .Select(OnFirstDay),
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
        IReadOnlyList<FinancialFact> sources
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
