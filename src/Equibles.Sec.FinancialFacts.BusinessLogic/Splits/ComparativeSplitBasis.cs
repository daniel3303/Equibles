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
/// <remarks>
/// Callers must verify the issuer and listing, reporting unit, fact scope and split history
/// coverage. Leave missing evidence unknown. The example tests do not establish historical validation.
/// </remarks>
public static class ComparativeSplitBasis
{
    public const int Version = 3;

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
        var issuer = splits.Where(s => s.EquityIssuerId == target.IssuerId);
        var rows = new List<StockSplit>();
        var destination = new List<StockSplit>();
        foreach (var group in SplitEvents.Group(issuer))
        {
            var authoritative = UndatedVerdicts(group);
            foreach (var row in group)
            {
                var known = authoritative.Contains(row);
                rows.Add(KnownOn(row, target.FiledDate, known));
                destination.Add(KnownOn(row, asOf, known));
            }
        }
        var kind = target.IsEps ? FactSplitKind.PerShare : FactSplitKind.StatedShareCount;
        var events = ComparativeSplitEvent.Group(rows, target.ListingId, kind);
        var candidate = events.FirstOrDefault(e => e.End > target.FiledDate);
        var decision =
            candidate == null ? null : Judge(target, evidence, events, historyFrom, candidate);
        var factors = ComparativeSplitEvent.Group(destination, target.ListingId, kind);
        var restatement = Restate(target, kind, factors, asOf, decision);
        return new(
            Version,
            target,
            historyFrom,
            asOf,
            [.. evidence],
            [.. rows.Select(SplitBasisRow.Of)],
            [.. destination.Select(SplitBasisRow.Of)],
            decision == null ? [] : [decision],
            restatement
        );
    }

    // Only a filed or manual ratio can decide an undated count verdict, including one
    // on a different row in the same group. Recheck that attribution without any counts.
    private static HashSet<StockSplit> UndatedVerdicts(List<StockSplit> group)
    {
        if (!group.Any(r => r.ShareCountEvidence != null && r.ShareCountEvidenceAsOf == null))
            return [];
        try
        {
            return SplitShareCountEvidence
                .Evaluate(group, [])
                .Where(v =>
                    v.Evidence != null
                    && v.Split.ShareCountEvidenceAsOf == null
                    && v.Split.ShareCountEvidence == v.Evidence
                )
                .Select(v => v.Split)
                .ToHashSet();
        }
        catch (OverflowException)
        {
            return [];
        }
    }

    // Some evidence is attached retrospectively to an older action. Don't leak the deciding
    // filing into a comparison as it stood before that filing.
    private static StockSplit KnownOn(StockSplit row, DateOnly day, bool authoritative) =>
        new()
        {
            Id = row.Id,
            EquityIssuerId = row.EquityIssuerId,
            EquityListingId = row.EquityListingId,
            EffectiveDate = row.EffectiveDate,
            Source = row.Source,
            Numerator = row.Numerator,
            Denominator = row.Denominator,
            ShareCountEvidence =
                authoritative || row.ShareCountEvidenceAsOf <= day ? row.ShareCountEvidence : null,
            ShareCountEvidenceAsOf =
                row.ShareCountEvidenceAsOf > day ? null : row.ShareCountEvidenceAsOf,
            PerShareEvidence = row.PerShareEvidenceAsOf <= day ? row.PerShareEvidence : null,
            PerShareEvidenceAsOf = row.PerShareEvidenceAsOf > day ? null : row.PerShareEvidenceAsOf,
            // The issuer announces what a ratio is of by its effective day, and before that day it moves nothing.
            DepositaryRatioOnly = row.DepositaryRatioOnly,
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
        // A later verdict can change the listing's event set. Only the very same dated
        // definitions can inherit the filing's exemption, even if a replacement has the same ratio.
        ComparativeSplitEvent reflected = null;
        if (decision?.Outcome == Reflected)
        {
            reflected = events.FirstOrDefault(e =>
                e.Rows.Select(r => r.Definition)
                    .SequenceEqual(decision.Event.Select(r => r.Definition))
            );
            if (
                reflected == null
                || !reflected.MovesBoth
                || reflected.Ambiguous
                || asOf < reflected.End
            )
                return raw;
        }
        var factors = new List<StockSplit>();
        foreach (var e in events.Where(e => e.End > target.FiledDate))
        {
            if (e.Start <= asOf && (e.Ambiguous || e.End > asOf))
                return raw;
            if (e == reflected)
                continue;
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
        if (target.IsCount && UnexplainedCount(target, facts, events))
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

    private static bool DateAgrees(SplitBasisFact fact, ComparativeSplitEvent split) =>
        fact.Statement?.EventDate is not { } date
        || split.Rows.Any(row => row.EffectiveDate == date);

    private static bool UnexplainedCount(
        SplitBasisFact count,
        SplitBasisFact[] facts,
        List<ComparativeSplitEvent> events
    )
    {
        var line = facts.Where(f => SameLine(f, count)).ToList();
        if (line.Count > MaximumVintages)
            return true;
        foreach (var (before, after) in line.Zip(line.Skip(1)))
        {
            var intervening = events
                .Where(e => e.End > before.FiledDate && e.End <= after.FiledDate)
                .ToList();
            if (intervening.Count == 0 && before.Value == after.Value)
                continue;
            if (
                intervening.Count is 0 or > MaximumEvents
                || intervening.Any(e => e.Ambiguous || !e.MovesBoth || e.Start <= before.FiledDate)
            )
                return true;
            var product = intervening.Aggregate(Ratio.One, (ratio, e) => ratio.Include(e.Rows[0]));
            var next = events.First(e => e.End > after.FiledDate);
            if (
                next.Ambiguous
                || product == Ratio.One
                || !OrdinaryChange(before, [before], [after], product, next)
            )
                return true;
        }
        return false;
    }

    private static bool OrdinaryChange(
        SplitBasisFact before,
        SplitBasisFact[] old,
        SplitBasisFact[] current,
        Ratio product,
        ComparativeSplitEvent upcoming
    )
    {
        var earlierLines = old.Where(f => f == before || before.IsEps && f.AppliesTo(before))
            .Take(MaximumLines + 1)
            .ToList();
        if (earlierLines.Count > MaximumLines)
            return false;
        var pairs = (
            from earlier in earlierLines
            join later in current on earlier.ConceptId equals later.ConceptId
            where SameLine(earlier, later)
            select (earlier, later)
        )
            .Take(MaximumLines + 1)
            .ToList();
        if (pairs.Count is 0 or > MaximumLines)
            return false;
        bool Fits(Ratio factor) =>
            pairs.All(pair => SplitBasisProof.Consistent(pair.earlier, pair.later, factor));
        if (!Fits(product))
            return false;
        if (product == Ratio.One)
            return pairs.All(pair => pair.earlier.Value == pair.later.Value);
        return !upcoming.Rows.Any(row => Fits(product.Include(row)));
    }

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
                    && UnexplainedCount(c, facts, events)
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

        var timeline = events
            .Where(e => e.End >= eps.PeriodStart && e.End <= candidate.End)
            .ToList();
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
        ComparativeSplitEvent carried = null;
        foreach (var (before, after) in line.Zip(line.Skip(1)))
        {
            var old = period[(before.FiledDate, before.AccessionNumber)].ToArray();
            var current = period[(after.FiledDate, after.AccessionNumber)].ToArray();
            var effective = Effective(after.FiledDate);
            var proof = SplitBasisProof.Compare(before, after, old, current, out var conflict);
            if (conflict)
                return Refuse("Conflicting EPS, weighted counts or applicable earnings");
            // Events already effective at the first filing compete in attribution but do
            // not multiply the change again. An earlier vintage can also be ahead of trading.
            var ordinary = Math.Max(basis, effective);
            var product = Ratio.One;
            for (var i = basis; i < ordinary; i++)
                product = product.Include(timeline[i].Rows[0]);
            // The target's candidate ends after every vintage in this line.
            var upcoming = timeline[effective];
            if (proof == null)
            {
                if (
                    basis > effective
                    || basis < effective && product == Ratio.One
                    || after.Statement?.EventDate != null && DateAgrees(after, upcoming)
                    || !OrdinaryChange(before, old, current, product, upcoming)
                )
                    return Refuse("The available figures do not isolate an ordinary change");
                missing = true;
                basis = effective;
                continue;
            }
            if (proof.Fits(product))
            {
                if (
                    basis <= effective
                    && upcoming.Rows.Any(row => proof.Fits(product.Include(row)))
                )
                    return Refuse("Reported precision cannot distinguish the two bases");
                if (ordinary > basis && !proof.Moved)
                    return Refuse("Intervening events do not establish a unique change");
                if (carried != null && ordinary == basis && !DateAgrees(after, carried))
                    return Refuse("The amendment identifies another event");
                if (ordinary > basis)
                    carried = null;
                basis = ordinary;
                continue;
            }
            if (missing)
                return Refuse("An intervening filing has no established basis");
            if (!proof.Moved || ordinary > effective)
                return Refuse("Unsupported change in the comparative");
            if (historyFrom == null || historyFrom > eps.PeriodStart)
                return Refuse("Incomplete split history");
            if (!DateAgrees(after, upcoming))
                return Refuse("The statement identifies another event");
            // The neighboring group can disprove uniqueness even though a filing cannot
            // skip the next action to absorb a more distant one.
            var neighbor = events.FirstOrDefault(e => e.Start > upcoming.End);
            if (
                upcoming.Rows.Any(row => !proof.Fits(product.Include(row)))
                || neighbor is { Ambiguous: true }
                || neighbor != null && neighbor.Rows.Any(row => proof.Fits(product.Include(row)))
                || HasAlternative(proof, timeline, basis, effective)
            )
                return Refuse("The change cannot be attributed uniquely to the next event");
            carried = upcoming;
            basis = effective + 1;
        }
        if (missing)
            return null;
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
