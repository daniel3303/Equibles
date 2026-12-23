using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// What one filer's figures lose and gain between the filter at a PR's base and at its head. A
/// figure is served when it is the latest-filed kept figure for its concept and period; each
/// change is judged by <see cref="FactJudges" />.
/// </summary>
public static class FilerComparison
{
    public const string NewlyRefusedRight = "newly-refused/right";
    public const string NewlyRefusedWrong = "newly-refused/wrong";
    public const string NewlyRefusedUnjudgeable = "newly-refused/unjudgeable";
    public const string NewlyKeptRight = "newly-kept/right";
    public const string NewlyKeptWrong = "newly-kept/wrong";
    public const string NewlyKeptUnjudgeable = "newly-kept/unjudgeable";
    public const string WrongNewlyServed = "wrong-newly-served";
    public const string WrongNoLongerServed = "wrong-no-longer-served";
    public const string WrongRefusalOnServedLatest = "wrong-refusal-on-served-latest";

    public static readonly IReadOnlyList<string> Buckets =
    [
        NewlyRefusedRight,
        NewlyRefusedWrong,
        NewlyRefusedUnjudgeable,
        NewlyKeptRight,
        NewlyKeptWrong,
        NewlyKeptUnjudgeable,
        WrongNewlyServed,
        WrongNoLongerServed,
        WrongRefusalOnServedLatest,
    ];

    public static FilerOutcome Compare(
        Filer filer,
        IReadOnlySet<int> baseRejected,
        IReadOnlySet<int> headRejected
    )
    {
        var outcome = new FilerOutcome(filer.Cik, filer.Name)
        {
            Facts = filer.Facts.Count,
            BaseRejected = baseRejected.Count,
            HeadRejected = headRejected.Count,
        };
        if (baseRejected.SetEquals(headRejected))
            return outcome;

        var facts = filer.Facts;
        var judges = new FactJudges(filer);
        var families = AliasFamilies(filer);
        var baseServed = Served(facts, baseRejected);
        var headServed = Served(facts, headRejected);
        var latest = LatestPeriods(facts, baseRejected);
        var headRefused = headRejected
            .Select(i => facts[i])
            .ToHashSet(ReferenceEqualityComparer.Instance);
        var headKeptByPeriod = facts
            .Where((_, i) => !headRejected.Contains(i))
            .ToLookup(f => FamilyPeriod(f, families));

        Verdict Judge(FinancialFact fact) => Judged(outcome, judges, fact);

        // The line still shows this figure at its period when any concept of its alias family keeps
        // a figure equal to it.
        bool StillShown(FinancialFact fact) =>
            headKeptByPeriod[FamilyPeriod(fact, families)]
                .Any(f => FactJudges.ApproximatelyEqual(f.Value, fact.Value));

        foreach (var i in headRejected.Except(baseRejected))
        {
            var fact = facts[i];
            var head = headServed.GetValueOrDefault(ServedKey(fact));
            var verdict = Judge(fact);
            outcome.Count(
                verdict == Verdict.Implausible ? NewlyRefusedRight
                : verdict == Verdict.Plausible
                && (head == null || Judge(head) != Verdict.Plausible)
                && !StillShown(fact)
                    ? NewlyRefusedWrong
                : NewlyRefusedUnjudgeable
            );
        }

        foreach (var i in baseRejected.Except(headRejected))
        {
            var fact = facts[i];
            var before = baseServed.GetValueOrDefault(ServedKey(fact));
            var verdict = Judge(fact);
            outcome.Count(
                verdict == Verdict.Implausible ? NewlyKeptWrong
                : verdict == Verdict.Plausible
                && (before == null || Judge(before) != Verdict.Plausible)
                    ? NewlyKeptRight
                : NewlyKeptUnjudgeable
            );
        }

        foreach (var key in baseServed.Keys.Union(headServed.Keys))
        {
            var before = baseServed.GetValueOrDefault(key);
            var after = headServed.GetValueOrDefault(key);
            if (
                before != null
                && after != null
                && FactJudges.ApproximatelyEqual(before.Value, after.Value)
            )
                continue;

            var beforeVerdict = before == null ? Verdict.Unknown : Judge(before);
            var afterVerdict = after == null ? Verdict.Unknown : Judge(after);
            if (afterVerdict == Verdict.Implausible && beforeVerdict != Verdict.Implausible)
            {
                outcome.Count(WrongNewlyServed);
                outcome.Violations.Add(
                    Violation(filer, ViolationKind.NewlyServesWrong, after, before, after, judges)
                );
            }
            else if (beforeVerdict == Verdict.Implausible && afterVerdict != Verdict.Implausible)
                outcome.Count(WrongNoLongerServed);

            // A plausible figure the base served at its line's latest period, refused by the head
            // with nothing plausible left in its place.
            if (
                before != null
                && headRefused.Contains(before)
                && latest.TryGetValue(SeriesKey(before), out var latestEnd)
                && before.PeriodEnd == latestEnd
                && beforeVerdict == Verdict.Plausible
                && afterVerdict != Verdict.Plausible
                && !StillShown(before)
            )
            {
                outcome.Count(WrongRefusalOnServedLatest);
                outcome.Violations.Add(
                    Violation(
                        filer,
                        ViolationKind.RefusesServedLatest,
                        before,
                        before,
                        after,
                        judges
                    )
                );
            }
        }

        return outcome;
    }

    private static Verdict Judged(FilerOutcome outcome, FactJudges judges, FinancialFact fact)
    {
        var verdicts = judges.Judge(fact);
        var combined = FactJudges.Combine(verdicts, out var conflict);
        outcome.RecordJudged(fact, verdicts, combined, conflict);
        return combined;
    }

    private static Violation Violation(
        Filer filer,
        ViolationKind kind,
        FinancialFact figure,
        FinancialFact before,
        FinancialFact after,
        FactJudges judges
    ) =>
        new(
            kind,
            filer.Cik,
            filer.Name,
            filer.ConceptNames[figure.FinancialConceptId],
            figure.Unit,
            figure.PeriodType == FactPeriodType.Duration ? figure.PeriodStart : null,
            figure.PeriodEnd,
            figure.Value,
            figure.AccessionNumber,
            figure.Form.DisplayName,
            before?.Value,
            after?.Value,
            string.Join(
                ", ",
                FactJudges.Names.Zip(judges.Judge(figure)).Select(p => $"{p.First}: {p.Second}")
            )
        );

    private static (Guid, string, string, FactPeriodType, DateOnly, DateOnly) ServedKey(
        FinancialFact f
    ) => (f.FinancialConceptId, f.Unit, f.DimensionsKey, f.PeriodType, f.PeriodStart, f.PeriodEnd);

    private static Dictionary<
        (Guid, string, string, FactPeriodType, DateOnly, DateOnly),
        FinancialFact
    > Served(List<FinancialFact> facts, IReadOnlySet<int> rejected)
    {
        var served =
            new Dictionary<
                (Guid, string, string, FactPeriodType, DateOnly, DateOnly),
                FinancialFact
            >();
        for (var i = 0; i < facts.Count; i++)
        {
            if (rejected.Contains(i))
                continue;
            var fact = facts[i];
            var key = ServedKey(fact);
            if (!served.TryGetValue(key, out var current) || IsLaterFiled(fact, current))
                served[key] = fact;
        }
        return served;
    }

    private static bool IsLaterFiled(FinancialFact fact, FinancialFact current) =>
        fact.FiledDate != current.FiledDate
            ? fact.FiledDate > current.FiledDate
            : string.CompareOrdinal(fact.AccessionNumber, current.AccessionNumber) > 0;

    // The line a reader draws: one concept, unit and period kind (instant, quarter, half year, nine
    // months, year or other).
    private static (Guid, string, string, FactPeriodType, int) SeriesKey(FinancialFact f) =>
        (f.FinancialConceptId, f.Unit, f.DimensionsKey, f.PeriodType, SpanClass(f));

    private static int SpanClass(FinancialFact f)
    {
        if (f.PeriodType == FactPeriodType.Instant)
            return 0;
        return (f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber) switch
        {
            >= 80 and <= 100 => 1,
            >= 170 and <= 190 => 2,
            >= 260 and <= 280 => 3,
            >= 350 and <= 380 => 4,
            _ => 5,
        };
    }

    private static Dictionary<(Guid, string, string, FactPeriodType, int), DateOnly> LatestPeriods(
        List<FinancialFact> facts,
        IReadOnlySet<int> rejected
    ) =>
        facts
            .Where((_, i) => !rejected.Contains(i))
            .GroupBy(SeriesKey)
            .ToDictionary(g => g.Key, g => g.Max(f => f.PeriodEnd));

    private static (Guid, string, string, FactPeriodType, DateOnly, DateOnly) FamilyPeriod(
        FinancialFact f,
        IReadOnlyDictionary<Guid, Guid> families
    ) =>
        (
            families.GetValueOrDefault(f.FinancialConceptId, f.FinancialConceptId),
            f.Unit,
            f.DimensionsKey,
            f.PeriodType,
            f.PeriodStart,
            f.PeriodEnd
        );

    // Concepts that one alias of the reader resolves to, joined transitively.
    private static Dictionary<Guid, Guid> AliasFamilies(Filer filer)
    {
        var parent = new Dictionary<Guid, Guid>();
        Guid Find(Guid id)
        {
            while (parent.TryGetValue(id, out var up) && up != id)
                id = up;
            return id;
        }

        foreach (var alias in FinancialConceptAliases.SupportedAliases)
        {
            if (!FinancialConceptAliases.TryResolve(alias, out var concepts))
                continue;
            var ids = concepts
                .Select(c => filer.ConceptIds.GetValueOrDefault((c.Taxonomy, c.Tag)))
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();
            foreach (var id in ids)
            {
                parent.TryAdd(id, id);
                var root = Find(id);
                var first = Find(ids[0]);
                if (root != first)
                    parent[root] = first;
            }
        }

        return parent.Keys.ToDictionary(id => id, Find);
    }
}
