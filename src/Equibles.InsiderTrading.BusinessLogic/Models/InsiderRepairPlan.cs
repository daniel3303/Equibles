using System.Text.Json;
using System.Text.Json.Serialization;

namespace Equibles.InsiderTrading.BusinessLogic.Models;

/// <summary>
/// The families a dry run found rows to change in, one JSON object a line. The writing pass changes
/// a family's rows only when the change equals the plan's; any other family is held unchanged.
/// </summary>
public sealed class InsiderRepairPlan
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Dictionary<string, string> _digests = new(StringComparer.Ordinal);

    /// <summary>Approves nothing: rows are brought up to date, but none is added or removed.</summary>
    public static InsiderRepairPlan None => new();

    public int Count => _digests.Count;

    public void Approve(InsiderFamilyRepair repair) => _digests[repair.Family] = repair.Digest;

    public bool Approves(InsiderFamilyRepair repair) =>
        !repair.ChangesRows
        || (
            _digests.TryGetValue(repair.Family, out var digest)
            && string.Equals(digest, repair.Digest, StringComparison.Ordinal)
        );

    /// <summary>A dry run's file; no path reads as <see cref="None"/>.</summary>
    public static async Task<InsiderRepairPlan> Load(string path)
    {
        var plan = new InsiderRepairPlan();
        if (string.IsNullOrWhiteSpace(path))
            return plan;
        await foreach (var line in File.ReadLinesAsync(path))
            if (!string.IsNullOrWhiteSpace(line))
            {
                var entry = JsonSerializer.Deserialize<Entry>(line, Options);
                plan._digests[entry.Family] = entry.Digest;
            }
        return plan;
    }

    public static string ToLine(InsiderFamilyRepair repair) =>
        JsonSerializer.Serialize(repair, Options);

    private sealed record Entry(string Family, string Digest);
}
