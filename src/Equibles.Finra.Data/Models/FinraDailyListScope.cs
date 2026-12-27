using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Equibles.Finra.Data.Models;

public static class FinraDailyListScope
{
    public const string Dataset = "otcMarket/otcDailyList";
    public static string Archive { get; } = Hash($"{Dataset}:unfiltered");

    public static string Connected(string seed) => Hash($"{Dataset}:connected:{seed}");

    public static string[] ReadConnectedAliases(string manifestJson)
    {
        using var manifest = JsonDocument.Parse(manifestJson);
        return
            manifest.RootElement.ValueKind == JsonValueKind.Object
            && manifest.RootElement.TryGetProperty("Filter", out var filter)
            && filter.ValueKind == JsonValueKind.Object
            && filter.TryGetProperty("Aliases", out var aliases)
            && aliases.ValueKind == JsonValueKind.Array
            ? aliases
                .EnumerateArray()
                .Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString())
                .ToArray()
            : [];
    }

    public static IEnumerable<FinraDailyListObservation> ReadArchiveReconciliations(
        string manifestJson
    )
    {
        if (manifestJson is null)
            return [];

        using var manifest = JsonDocument.Parse(manifestJson);
        if (!manifest.RootElement.TryGetProperty("Filter", out var filter))
            return [];

        return
            filter.TryGetProperty("ArchiveReconciliations", out var accepted)
            || filter.TryGetProperty("Reconciliations", out accepted)
            ? accepted.Deserialize<FinraDailyListObservation[]>()
            : [];
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
