using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.FinancialFactsReplay;

/// <summary>One filer's counts, violations and judge coverage between base and head.</summary>
public sealed class FilerOutcome(long cik, string name)
{
    public long Cik { get; } = cik;
    public string Name { get; } = name;
    public int Facts { get; init; }
    public int BaseRejected { get; init; }
    public int HeadRejected { get; init; }
    public Dictionary<string, int> Counts { get; } = [];
    public List<Violation> Violations { get; } = [];

    // Per judge, then combined: how many distinct judged figures each called Plausible and
    // Implausible, and how many the judges disagreed on.
    public int[] Plausible { get; } = new int[FactJudges.Names.Count + 1];
    public int[] Implausible { get; } = new int[FactJudges.Names.Count + 1];
    public int Judged { get; private set; }
    public int Conflicts { get; private set; }

    private readonly HashSet<FinancialFact> _judged = new(ReferenceEqualityComparer.Instance);

    public void Count(string bucket) => Counts[bucket] = Counts.GetValueOrDefault(bucket) + 1;

    public void RecordJudged(
        FinancialFact fact,
        IReadOnlyList<Verdict> verdicts,
        Verdict combined,
        bool conflict
    )
    {
        if (!_judged.Add(fact))
            return;
        Judged++;
        if (conflict)
            Conflicts++;
        for (var j = 0; j <= verdicts.Count; j++)
        {
            var verdict = j < verdicts.Count ? verdicts[j] : combined;
            if (verdict == Verdict.Plausible)
                Plausible[j]++;
            else if (verdict == Verdict.Implausible)
                Implausible[j]++;
        }
    }
}
