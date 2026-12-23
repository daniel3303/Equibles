using System.Globalization;
using System.Text;
using Newtonsoft.Json;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// Totals of a base-to-head comparison over the corpus, the gate's decision, and its Markdown and
/// JSON renderings.
/// </summary>
public sealed class ReplayReport
{
    private readonly object _gate = new();
    private readonly List<FilerOutcome> _changed = [];

    public string BaseLabel { get; init; }
    public string HeadLabel { get; init; }
    public string Corpus { get; init; }
    public int Filers { get; private set; }
    public long Facts { get; private set; }
    public long BaseRejected { get; private set; }
    public long HeadRejected { get; private set; }
    public List<string> Unreadable { get; } = [];
    public List<string> Mismatched { get; } = [];
    public List<(string Entry, string Side)> TimedOut { get; } = [];
    public List<Violation> Violations { get; } = [];
    public List<(Violation Violation, string Reason)> Acknowledged { get; } = [];
    public List<Acknowledgement> Stale { get; } = [];

    public void Add(FilerOutcome outcome)
    {
        lock (_gate)
        {
            Filers++;
            Facts += outcome.Facts;
            BaseRejected += outcome.BaseRejected;
            HeadRejected += outcome.HeadRejected;
            if (outcome.Counts.Count > 0 || outcome.Judged > 0)
                _changed.Add(outcome);
        }
    }

    public void AddUnreadable(string entry)
    {
        lock (_gate)
            Unreadable.Add(entry);
    }

    public void AddTimedOut(string entry, bool atHead, bool atBase)
    {
        lock (_gate)
            TimedOut.Add(
                (
                    entry,
                    atHead && atBase ? "base and head"
                    : atHead ? "head"
                    : "base"
                )
            );
    }

    public void AddMismatch(string entry)
    {
        lock (_gate)
            Mismatched.Add(entry);
    }

    /// <summary>Splits the violations into acknowledged and not, and finds stale entries.</summary>
    public void Settle(IReadOnlyList<Acknowledgement> acknowledgements)
    {
        var used = new HashSet<Acknowledgement>();
        foreach (
            var violation in _changed
                .SelectMany(o => o.Violations)
                .OrderBy(v => v.Cik)
                .ThenBy(v => v.Concept, StringComparer.Ordinal)
                .ThenBy(v => v.PeriodEnd)
        )
        {
            var match = acknowledgements.FirstOrDefault(a => a.Matches(violation));
            if (match == null)
                Violations.Add(violation);
            else
            {
                used.Add(match);
                Acknowledged.Add((violation, match.Reason));
            }
        }
        Stale.AddRange(acknowledgements.Where(a => !used.Contains(a)));
    }

    public bool Invalid => Mismatched.Count > 0;

    // A filer only the head cannot finish is a regression the importer would hit too.
    public bool Failed => Violations.Count > 0 || TimedOut.Any(t => t.Side == "head");

    public int Total(string bucket) => _changed.Sum(o => o.Counts.GetValueOrDefault(bucket));

    public List<(long Cik, string Name, int Count)> FilersIn(string bucket) =>
        _changed
            .Where(o => o.Counts.GetValueOrDefault(bucket) > 0)
            .Select(o => (o.Cik, o.Name, o.Counts[bucket]))
            .OrderByDescending(f => f.Item3)
            .ThenBy(f => f.Cik)
            .ToList();

    public string Markdown()
    {
        var md = new StringBuilder();
        var verdict =
            Invalid ? "invalid: base and head read the corpus differently"
            : Failed
                ? $"failed: {Violations.Count} unacknowledged violation(s), {TimedOut.Count(t => t.Side == "head")} filer(s) the head did not finish"
            : "passed";
        md.AppendLine("## Financial facts quality filter replay");
        md.AppendLine();
        md.AppendLine($"Base `{BaseLabel}`, head `{HeadLabel}`, corpus `{Corpus}`: **{verdict}**.");
        md.AppendLine();
        md.AppendLine(
            $"{Filers:N0} filers, {Facts:N0} facts; refused at base {BaseRejected:N0}, at head {HeadRejected:N0}; "
                + $"{_changed.Count:N0} filers changed. Unreadable entries: {Unreadable.Count}."
        );
        if (TimedOut.Count > 0)
            md.AppendLine(
                $"\nFilers the filter did not finish within the budget, left out of the comparison: "
                    + string.Join(", ", TimedOut.Select(t => $"{t.Entry} ({t.Side})"))
            );
        if (Mismatched.Count > 0)
            md.AppendLine(
                $"\nFilers whose facts differ between base and head ({Mismatched.Count}): {string.Join(", ", Mismatched.Take(20))}"
            );
        md.AppendLine();
        md.AppendLine("| Change | Right | Wrong | Unjudgeable |");
        md.AppendLine("|---|---:|---:|---:|");
        md.AppendLine(
            Row(
                "Newly refused",
                FilerComparison.NewlyRefusedRight,
                FilerComparison.NewlyRefusedWrong,
                FilerComparison.NewlyRefusedUnjudgeable
            )
        );
        md.AppendLine(
            Row(
                "Newly kept",
                FilerComparison.NewlyKeptRight,
                FilerComparison.NewlyKeptWrong,
                FilerComparison.NewlyKeptUnjudgeable
            )
        );
        md.AppendLine();
        md.AppendLine("| Served figures | Figures | Filers |");
        md.AppendLine("|---|---:|---:|");
        foreach (
            var (label, bucket) in new[]
            {
                ("Wrong figure newly served (gate)", FilerComparison.WrongNewlyServed),
                (
                    "Wrong refusal on a served latest period (gate)",
                    FilerComparison.WrongRefusalOnServedLatest
                ),
                ("Wrong figure no longer served", FilerComparison.WrongNoLongerServed),
            }
        )
            md.AppendLine($"| {label} | {Total(bucket):N0} | {FilersIn(bucket).Count:N0} |");

        md.AppendLine();
        md.AppendLine(
            "Judge coverage over every changed figure and every served figure that changed "
                + "(Plausible and Implausible are scale verdicts; the rest is unjudgeable):"
        );
        md.AppendLine();
        md.AppendLine("| Judge | Plausible | Implausible | Unjudgeable |");
        md.AppendLine("|---|---:|---:|---:|");
        var judged = _changed.Sum(o => o.Judged);
        for (var j = 0; j <= FactJudges.Names.Count; j++)
        {
            var plausible = _changed.Sum(o => o.Plausible[j]);
            var implausible = _changed.Sum(o => o.Implausible[j]);
            var name = j < FactJudges.Names.Count ? FactJudges.Names[j] : "**combined**";
            md.AppendLine(
                $"| {name} | {plausible:N0} | {implausible:N0} | {Share(judged - plausible - implausible, judged)} |"
            );
        }
        md.AppendLine();
        md.AppendLine(
            $"{judged:N0} figures judged; the judges disagreed on {_changed.Sum(o => o.Conflicts):N0}, which count as unjudgeable."
        );

        AppendViolations(md, "Unacknowledged violations", Violations, null);
        if (Acknowledged.Count > 0)
            AppendViolations(
                md,
                "Acknowledged violations",
                Acknowledged.Select(a => a.Violation).ToList(),
                Acknowledged.Select(a => a.Reason).ToList()
            );
        if (Stale.Count > 0)
        {
            md.AppendLine();
            md.AppendLine($"Stale acknowledgements (matched nothing; remove them): {Stale.Count}");
            foreach (var stale in Stale)
                md.AppendLine(
                    $"- {stale.Kind} CIK {stale.Cik} {stale.Concept} {stale.Unit} {stale.PeriodStart} {stale.PeriodEnd} {stale.Value}"
                );
        }

        md.AppendLine();
        md.AppendLine("Filers behind each count (largest first):");
        foreach (var bucket in FilerComparison.Buckets)
        {
            var filers = FilersIn(bucket);
            if (filers.Count == 0)
                continue;
            md.AppendLine(
                $"- {bucket}: "
                    + string.Join(
                        "; ",
                        filers.Take(15).Select(f => $"{f.Cik} {Truncate(f.Name, 32)} ({f.Count})")
                    )
                    + (filers.Count > 15 ? $"; and {filers.Count - 15} more" : "")
            );
        }
        return md.ToString();
    }

    public string Json() =>
        JsonConvert.SerializeObject(
            new
            {
                baseLabel = BaseLabel,
                headLabel = HeadLabel,
                corpus = Corpus,
                result = Invalid ? "invalid"
                : Failed ? "failed"
                : "passed",
                filers = Filers,
                facts = Facts,
                baseRejected = BaseRejected,
                headRejected = HeadRejected,
                unreadable = Unreadable,
                mismatched = Mismatched,
                timedOut = TimedOut.Select(t => new { entry = t.Entry, side = t.Side }),
                totals = FilerComparison.Buckets.ToDictionary(b => b, Total),
                filersByBucket = FilerComparison.Buckets.ToDictionary(
                    b => b,
                    b =>
                        FilersIn(b)
                            .Select(f => new
                            {
                                cik = f.Cik,
                                name = f.Name,
                                count = f.Count,
                            })
                ),
                judges = Enumerable
                    .Range(0, FactJudges.Names.Count + 1)
                    .Select(j => new
                    {
                        judge = j < FactJudges.Names.Count ? FactJudges.Names[j] : "combined",
                        plausible = _changed.Sum(o => o.Plausible[j]),
                        implausible = _changed.Sum(o => o.Implausible[j]),
                    }),
                judged = _changed.Sum(o => o.Judged),
                conflicts = _changed.Sum(o => o.Conflicts),
                violations = Violations.Select(Entry),
                acknowledged = Acknowledged.Select(a => new
                {
                    violation = Entry(a.Violation),
                    reason = a.Reason,
                }),
                stale = Stale,
            },
            Formatting.Indented
        );

    // The acknowledgement entry that would accept this violation, plus what the judges said.
    private static object Entry(Violation v) =>
        new
        {
            kind = Acknowledgement.KindName(v.Kind),
            cik = v.Cik,
            concept = v.Concept,
            unit = v.Unit,
            periodStart = v.PeriodStart,
            periodEnd = v.PeriodEnd,
            value = v.Value,
            name = v.Name,
            accession = v.Accession,
            form = v.Form,
            baseServed = v.BaseServed,
            headServed = v.HeadServed,
            judges = v.Judges,
        };

    private string Row(string label, string right, string wrong, string unjudgeable) =>
        $"| {label} | {Cell(right)} | {Cell(wrong)} | {Cell(unjudgeable)} |";

    private string Cell(string bucket) =>
        $"{Total(bucket):N0} ({FilersIn(bucket).Count:N0} filers)";

    private static void AppendViolations(
        StringBuilder md,
        string title,
        IReadOnlyList<Violation> violations,
        IReadOnlyList<string> reasons
    )
    {
        md.AppendLine();
        md.AppendLine($"{title}: {violations.Count}");
        if (violations.Count == 0)
            return;
        md.AppendLine();
        md.AppendLine(
            "| Kind | CIK | Filer | Concept | Unit | Period | Figure | Form | Base served | Head served | Judges |"
                + (reasons == null ? "" : " Reason |")
        );
        md.AppendLine(
            "|---|---|---|---|---|---|---:|---|---:|---:|---|" + (reasons == null ? "" : "---|")
        );
        for (var i = 0; i < Math.Min(violations.Count, 200); i++)
        {
            var v = violations[i];
            md.AppendLine(
                $"| {Acknowledgement.KindName(v.Kind)} | {v.Cik} | {Truncate(v.Name, 28)} | {v.Concept} | {v.Unit} | "
                    + $"{(v.PeriodStart == null ? "" : $"{v.PeriodStart:yyyy-MM-dd} to ")}{v.PeriodEnd:yyyy-MM-dd} | "
                    + $"{Number(v.Value)} | {v.Form} {v.Accession} | {Number(v.BaseServed)} | {Number(v.HeadServed)} | {v.Judges} |"
                    + (reasons == null ? "" : $" {reasons[i]} |")
            );
        }
        if (violations.Count > 200)
            md.AppendLine($"\n{violations.Count - 200} more in report.json.");
    }

    private static string Number(decimal? value) =>
        value?.ToString("#,0.##", CultureInfo.InvariantCulture) ?? "none";

    private static string Share(long part, long whole) =>
        whole == 0 ? "0" : $"{part:N0} ({100.0 * part / whole:F1}%)";

    private static string Truncate(string text, int length) =>
        text == null ? ""
        : text.Length <= length ? text.Replace('|', '/')
        : text[..length].Replace('|', '/') + "…";
}
