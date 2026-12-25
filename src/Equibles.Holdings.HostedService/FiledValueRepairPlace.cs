using System.Text.Json;
using Equibles.Worker.Steps;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// How far the filed-value repair got: the phases done in this round, which an attempt after a
/// failure skips, and the revision's frontier, which carries over to the next round.
/// </summary>
internal sealed class FiledValueRepairPlace
{
    public Guid RoundId { get; init; }

    public HashSet<string> Done { get; init; } = [];

    /// <summary>The last holding the revision examined; empty starts from the first.</summary>
    public Guid Frontier { get; set; }

    public static FiledValueRepairPlace Read(WorkerStepRun run)
    {
        var place =
            run.Place == null ? null : JsonSerializer.Deserialize<FiledValueRepairPlace>(run.Place);
        return place?.RoundId == run.RoundId
            ? place
            : new FiledValueRepairPlace
            {
                RoundId = run.RoundId,
                Frontier = place?.Frontier ?? Guid.Empty,
            };
    }

    public string Write() => JsonSerializer.Serialize(this);
}
