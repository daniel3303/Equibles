using System.Text.Json;
using Equibles.Worker.Steps;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// Where the bulk data set walk stands in its round. An imported data set is marked in
/// <see cref="Data.Models.ProcessedDataSet"/>; this holds what has no mark there.
/// </summary>
internal sealed class DataSetWalkPlace
{
    public DateTime RoundStartedAt { get; init; }

    /// <summary>The data sets asked for in this round, whatever came of it.</summary>
    public HashSet<string> Asked { get; init; } = [];

    /// <summary>Those that failed and are tried once more at the end of the walk, oldest first.</summary>
    public List<string> Failed { get; init; } = [];

    // A place an earlier round left would hide data sets that a rescan, or their publication, made
    // due since.
    public static DataSetWalkPlace Read(WorkerStepRun run)
    {
        var place =
            run.Place == null ? null : JsonSerializer.Deserialize<DataSetWalkPlace>(run.Place);
        return place?.RoundStartedAt == run.RoundStartedAt
            ? place
            : new DataSetWalkPlace { RoundStartedAt = run.RoundStartedAt };
    }

    public string Write() => JsonSerializer.Serialize(this);
}
