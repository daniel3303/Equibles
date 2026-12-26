using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using static Equibles.Sec.FinancialFacts.BusinessLogic.Splits.SplitBasisOutcome;
using Ratio = Equibles.Sec.FinancialFacts.BusinessLogic.Splits.SplitBasisProof.Ratio;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// Evaluates one exact filed EPS or weighted-average count. Supply all its filing's lines and
/// their earlier vintages, and all neighboring issuer events including other listings. HistoryFrom
/// is the start of verified continuous coverage through the candidate, null when unknown.
/// AsOf selects the destination basis. Only filings known on the target filing day can testify.
/// </summary>
public static class ComparativeSplitBasis
{
    public const int Version = 1;

    // At most 4,096 competing products per comparison. Never truncate a long history to fit.
    private const int MaximumEvents = 12;
    private const int MaximumVintages = 32;
    private const int MaximumLines = 64;

    public static SplitBasisEvaluation Evaluate(
        SplitBasisFact target,
        IReadOnlyCollection<SplitBasisFact> facts,
        IReadOnlyCollection<StockSplit> splits,
        DateOnly? historyFrom,
        DateOnly asOf
    )
    {
        if (
            target.ListingId == Guid.Empty
            || target.IssuerId == Guid.Empty
            || target.ConceptId == Guid.Empty
            || string.IsNullOrWhiteSpace(target.ReportingUnit)
            || string.IsNullOrWhiteSpace(target.AccessionNumber)
            || target.DimensionsKey == null
            || target.PeriodStart >= target.PeriodEnd
            || target.PeriodEnd > target.FiledDate
            || !target.IsEps && !target.IsCount
        )
            throw new ArgumentException(
                "Expected filed EPS or weighted-average shares.",
                nameof(target)
            );
        if (!facts.Contains(target))
            throw new ArgumentException(
                "The exact observation must still be present.",
                nameof(target)
            );

        var evidence = facts
            .Where(f =>
                f.IssuerId == target.IssuerId
                && f.ListingId == target.ListingId
                && f.ReportingUnit == target.ReportingUnit
                && f.DimensionsKey == target.DimensionsKey
                && f.FiledDate <= target.FiledDate
            )
            .Distinct()
            .OrderBy(f => f.FiledDate)
            .ThenBy(f => f.AccessionNumber, StringComparer.Ordinal)
            .ThenBy(f => f.ConceptId)
            .ToArray();
        var rows = splits
            .Where(s => s.EquityIssuerId == target.IssuerId)
            .Select(s => KnownOn(s, target.FiledDate))
            .OrderBy(s => s.EffectiveDate)
            .ThenBy(s => s.Id)
            .ToArray();
        var kind = target.IsEps ? FactSplitKind.PerShare : FactSplitKind.StatedShareCount;
        var events = ComparativeSplitEvent.Group(rows, target.ListingId, kind);
        var candidate = events.FirstOrDefault(e => e.End > target.FiledDate);
        var decision =
            candidate == null ? null : Judge(target, evidence, events, historyFrom, candidate);
        var restatement = Restate(target, kind, events, asOf, decision);
        return new(
            Version,
            target,
            historyFrom,
            asOf,
            [.. evidence],
            [.. rows.Select(SplitBasisRow.Of)],
            decision == null ? [] : [decision],
            restatement
        );
    }

    // Some evidence is attached retrospectively to an older action. Don't leak the deciding
    // filing into a comparison as it stood before that filing.
    private static StockSplit KnownOn(StockSplit row, DateOnly day) =>
        new()
        {
            Id = row.Id,
            EquityIssuerId = row.EquityIssuerId,
            EquityListingId = row.EquityListingId,
            EffectiveDate = row.EffectiveDate,
            Source = row.Source,
            Numerator = row.Numerator,
            Denominator = row.Denominator,
            ShareCountEvidence = row.ShareCountEvidenceAsOf <= day ? row.ShareCountEvidence : null,
            ShareCountEvidenceAsOf =
                row.ShareCountEvidenceAsOf > day ? null : row.ShareCountEvidenceAsOf,
            PerShareEvidence = row.PerShareEvidenceAsOf <= day ? row.PerShareEvidence : null,
            PerShareEvidenceAsOf = row.PerShareEvidenceAsOf > day ? null : row.PerShareEvidenceAsOf,
        };

    private static FactSplitRestatement Restate(
        SplitBasisFact target,
        FactSplitKind kind,
        List<ComparativeSplitEvent> events,
        DateOnly asOf,
        SplitBasisFinding decision
    )
    {
        var raw = new FactSplitRestatement(target.Value, kind, false, true);
        if (asOf < target.FiledDate || decision?.Outcome == Unresolved)
            return raw;
        var factors = new List<StockSplit>();
        foreach (var e in events.Where(e => e.End > target.FiledDate))
        {
            if (e.Start <= asOf && (e.Ambiguous || e.End > asOf))
                return raw;
            if (decision?.Outcome == Reflected && e.Rows == decision.Event)
            {
                if (asOf < e.End)
                    return raw;
                continue;
            }
            if (e.Start <= target.FiledDate)
                return raw;
            if (e.End <= asOf)
                factors.Add(e.Factor);
        }
        try
        {
            if (SplitAdjustment.PriceSeriesFactor(target.FiledDate, factors) == 0)
                return raw;
            return FactSplitBasis.Restate(
                target.Value,
                kind,
                target.PeriodEnd,
                target.FiledDate,
                factors,
                target.ListingId
            );
        }
        catch (OverflowException)
        {
            return raw;
        }
    }

    private static SplitBasisFinding Judge(
        SplitBasisFact target,
        SplitBasisFact[] facts,
        List<ComparativeSplitEvent> events,
        DateOnly? historyFrom,
        ComparativeSplitEvent candidate
    )
    {
        SplitBasisFinding Refuse(string reason) => new(Unresolved, reason, candidate.Rows);
        if (candidate.Ambiguous)
            return Refuse("Conflicting or invalid event definitions");

        var filing = facts
            .Where(f =>
                f.FiledDate == target.FiledDate
                && f.AccessionNumber == target.AccessionNumber
                && f.IsEps
                && (!target.IsEps || f.Unit == target.Unit)
            )
            .ToList();
        if (filing.Count > MaximumLines)
            return Refuse("Too many EPS lines for an unambiguous comparison");
        bool Paired(SplitBasisFact eps) =>
            eps == target || target.IsCount && SamePeriod(target, eps) && target.AppliesTo(eps);
        var decisions = filing
            .Where(Paired)
            .Select(eps => Trace(eps, facts, events, historyFrom, candidate))
            .OfType<SplitBasisFinding>()
            .ToList();
        if (decisions.Any(x => x.Outcome == Unresolved))
            return decisions.First(x => x.Outcome == Unresolved);
        if (decisions.Select(x => x.Outcome).Distinct().Count() > 1)
            return Refuse("Inconsistent EPS and count bases");
        if (decisions.Count > 0)
        {
            if (
                target.IsCount
                && !facts.Any(f => SameLine(f, target) && f.FiledDate < target.FiledDate)
            )
                return Refuse("This weighted count has no earlier observation");
            return decisions[0];
        }

        // A proven restatement raises a question about an unpaired sibling. It cannot answer it.
        if (
            filing.Any(eps =>
                !Paired(eps)
                && Trace(eps, facts, events, historyFrom, candidate)?.Outcome == Reflected
            )
        )
            return Refuse("Unpaired line in a restated filing");
        if (
            target.IsCount
            && facts.Any(f =>
                SameLine(f, target) && f.FiledDate < target.FiledDate && f.Value != target.Value
            )
        )
            return Refuse("Weighted shares changed without paired EPS");
        return null;
    }

    private static bool SamePeriod(SplitBasisFact a, SplitBasisFact b) =>
        a.PeriodStart == b.PeriodStart && a.PeriodEnd == b.PeriodEnd;

    private static bool SameLine(SplitBasisFact a, SplitBasisFact b) =>
        SamePeriod(a, b)
        && a.ConceptId == b.ConceptId
        && a.Taxonomy == b.Taxonomy
        && a.Tag == b.Tag
        && a.Unit == b.Unit;

    private static SplitBasisFinding Trace(
        SplitBasisFact eps,
        SplitBasisFact[] facts,
        List<ComparativeSplitEvent> events,
        DateOnly? historyFrom,
        ComparativeSplitEvent candidate
    )
    {
        SplitBasisFinding Refuse(string reason) => new(Unresolved, reason, candidate.Rows);
        var line = facts.Where(f => SameLine(f, eps)).ToList();
        if (line.Count < 2)
        {
            var counts = facts.Where(f => SamePeriod(f, eps) && f.IsCount && f.AppliesTo(eps));
            if (
                counts.Any(c =>
                    c.AccessionNumber == eps.AccessionNumber
                    && c.FiledDate == eps.FiledDate
                    && facts.Any(f =>
                        SameLine(f, c) && f.FiledDate < c.FiledDate && f.Value != c.Value
                    )
                )
            )
                return Refuse("Weighted shares changed without like-for-like EPS");
            return null;
        }
        if (
            line.Count > MaximumVintages
            || line.GroupBy(f => f.FiledDate).Any(g => g.Count() > 1)
            || line.GroupBy(f => f.AccessionNumber).Any(g => g.Count() > 1)
            || line.Any(f =>
                f.FiledDate < f.PeriodEnd || string.IsNullOrWhiteSpace(f.AccessionNumber)
            )
        )
            return Refuse("Ambiguous filing sequence");

        var timeline = events.Where(e => e.End > eps.PeriodEnd && e.End <= candidate.End).ToList();
        if (timeline.Count > MaximumEvents || timeline.Any(e => e.Ambiguous || !e.MovesBoth))
            return Refuse("Ambiguous event history");

        if (timeline.Any(e => e.Start <= line[0].FiledDate && e.End > line[0].FiledDate))
            return Refuse("The initial filing falls between event dates");
        var period = facts
            .Where(f => SamePeriod(f, eps))
            .ToLookup(f => (f.FiledDate, f.AccessionNumber));
        int Effective(DateOnly filed) => timeline.Count(e => e.End <= filed);
        var basis = Effective(line[0].FiledDate);
        var missing = false;
        foreach (var (before, after) in line.Zip(line.Skip(1)))
        {
            var old = period[(before.FiledDate, before.AccessionNumber)].ToArray();
            var current = period[(after.FiledDate, after.AccessionNumber)].ToArray();
            var effective = Effective(after.FiledDate);
            var proof = SplitBasisProof.Compare(before, after, old, current, out var conflict);
            if (conflict)
                return Refuse("Conflicting EPS, weighted counts or applicable earnings");
            if (proof == null)
            {
                if (
                    before.Value == after.Value
                    && basis == effective
                    && !current.Any(c =>
                        c.IsCount
                        && c.AppliesTo(after)
                        && old.Any(o => SameLine(o, c) && o.Value != c.Value)
                    )
                )
                {
                    missing = true;
                    continue;
                }
                return Refuse("Missing or conflicting EPS, weighted count, precision or numerator");
            }
            if (missing)
            {
                if (basis == effective && proof.Fits(Ratio.One))
                    continue;
                return Refuse("An intervening filing has no established basis");
            }

            // Start at the basis actually reached by the earlier vintage. Its next amendment
            // can already be on the approaching event's basis even if both predate trading.
            var ordinary = Math.Max(basis, effective);
            var product = Ratio.One;
            for (var i = basis; i < ordinary; i++)
                product = product.Include(timeline[i].Rows[0]);
            if (proof.Fits(product))
            {
                if (
                    ordinary == basis
                    && basis == effective
                    && effective < timeline.Count
                    && proof.Fits(product.Include(timeline[effective].Rows[0]))
                )
                    return Refuse("Reported precision cannot distinguish the two bases");
                if (ordinary > basis && !proof.Moved)
                    return Refuse("Intervening events do not establish a unique change");
                basis = ordinary;
                continue;
            }
            if (!proof.Moved || ordinary > effective || effective >= timeline.Count)
                return Refuse("Unsupported change in the comparative");
            if (historyFrom == null || historyFrom > eps.PeriodEnd)
                return Refuse("Incomplete split history");
            var next = timeline[effective];
            if (
                after.Statement?.EventDate is { } date
                && !next.Rows.Any(row => row.EffectiveDate == date)
            )
                return Refuse("The statement identifies another event");
            // The neighboring group can disprove uniqueness even though a filing cannot
            // skip the next action to absorb a more distant one.
            var neighbor = events.FirstOrDefault(e => e.Start > next.End);
            if (
                next.Rows.Any(row => !proof.Fits(product.Include(row)))
                || neighbor is { Ambiguous: false }
                    && neighbor.Rows.Any(row => proof.Fits(product.Include(row)))
                || HasAlternative(proof, timeline, basis, effective)
            )
                return Refuse("The change cannot be attributed uniquely to the next event");
            basis = effective + 1;
        }
        if (missing)
            return basis == timeline.Count
                ? Refuse("An amendment lacks supporting evidence")
                : null;
        return basis == timeline.Count
            ? new(
                Reflected,
                "EPS and weighted shares already reflect the next event",
                candidate.Rows
            )
            : new(Ordinary, "The filing-date basis explains the comparative", candidate.Rows);
    }

    private static bool HasAlternative(
        SplitBasisProof proof,
        List<ComparativeSplitEvent> events,
        int basis,
        int next
    )
    {
        // A matching subset can be a missed earlier adjustment, a repeat, or a cycle
        // whose product cancels. Count the expected contiguous path only once.
        bool Search(int index, Ratio product, bool different)
        {
            if (index > next)
                return different && proof.Fits(product);
            return Search(index + 1, product, different || index >= basis)
                || Search(
                    index + 1,
                    product.Include(events[index].Rows[0]),
                    different || index < basis
                );
        }
        return Search(0, Ratio.One, false);
    }
}
