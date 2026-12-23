using System.Collections.Immutable;
using System.Text.Json;
using Equibles.Sec.Data.Models;

namespace Equibles.Worker.Steps;

/// <summary>
/// A worker's round as its <see cref="BackfillState"/> row holds it. Immutable, so a write that
/// fails leaves the last stored state in memory.
/// </summary>
internal sealed record WorkerRoundState
{
    public Guid RoundId { get; init; }
    public DateTime StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }

    /// <summary>The step to run next; null once the round is closed.</summary>
    public string Step { get; init; }

    public int Failures { get; init; }
    public DateTime? RetryAt { get; init; }

    /// <summary>Saved places by step.</summary>
    public ImmutableSortedDictionary<string, string> Places { get; init; } = Empty;

    /// <summary>The steps this round has finished.</summary>
    public ImmutableSortedSet<string> Finished { get; init; } = NoNames;

    /// <summary>The steps this round goes without, each with the reason.</summary>
    public ImmutableSortedDictionary<string, string> Unfinished { get; init; } = Empty;

    private static ImmutableSortedDictionary<string, string> Empty { get; } =
        ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    private static ImmutableSortedSet<string> NoNames { get; } =
        ImmutableSortedSet.Create<string>(StringComparer.Ordinal);

    public bool HasSettled(string step) => Finished.Contains(step) || Unfinished.ContainsKey(step);

    /// <summary>The failures and the pause belong to the step they were stored for.</summary>
    public WorkerRoundState At(string step) =>
        step == Step ? this : this with { Step = step, Failures = 0, RetryAt = null };

    public WorkerRoundState WithPlace(string step, string place) =>
        this with
        {
            Places = place == null ? Places.Remove(step) : Places.SetItem(step, place),
        };

    public static WorkerRoundState Read(BackfillState row) =>
        new()
        {
            RoundId = row.RoundId.GetValueOrDefault(),
            StartedAt = row.StartedAt.GetValueOrDefault(),
            FinishedAt = row.FinishedAt,
            Step = row.Step,
            Failures = row.Failures ?? 0,
            RetryAt = row.RetryAt,
            Places = Parse(row.Places),
            Finished =
                row.Finished == null
                    ? NoNames
                    : NoNames.Union(JsonSerializer.Deserialize<string[]>(row.Finished)),
            Unfinished = Parse(row.Unfinished),
        };

    public BackfillState ToRow(string worker, Guid runToken) =>
        new()
        {
            Name = worker,
            RoundId = RoundId,
            RunToken = runToken,
            StartedAt = StartedAt,
            FinishedAt = FinishedAt,
            Step = Step,
            Failures = Failures == 0 ? null : Failures,
            RetryAt = RetryAt,
            Places = Format(Places),
            Finished = Finished.IsEmpty ? null : JsonSerializer.Serialize(Finished),
            Unfinished = Format(Unfinished),
        };

    private static ImmutableSortedDictionary<string, string> Parse(string json) =>
        json == null
            ? Empty
            : Empty.AddRange(JsonSerializer.Deserialize<Dictionary<string, string>>(json));

    private static string Format(ImmutableSortedDictionary<string, string> entries) =>
        entries.IsEmpty ? null : JsonSerializer.Serialize(entries);
}
