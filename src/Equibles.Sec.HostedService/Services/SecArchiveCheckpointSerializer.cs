using System.Text.Json;
using System.Text.Json.Serialization;
using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// The stored form of a checkpoint. One written under another version reads as none, so the
/// listing is read again; documents already held are still found in storage, not downloaded.
/// </summary>
internal static class SecArchiveCheckpointSerializer
{
    private const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(SecArchiveCheckpoint checkpoint) =>
        JsonSerializer.Serialize(new Envelope(CurrentVersion, checkpoint), Options);

    public static SecArchiveCheckpoint Deserialize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        using var document = JsonDocument.Parse(text);
        return
            document.RootElement.TryGetProperty(nameof(Envelope.Version), out var version)
            && version.GetInt32() == CurrentVersion
            ? document.RootElement.Deserialize<Envelope>(Options).Checkpoint
            : null;
    }

    private sealed record Envelope(int Version, SecArchiveCheckpoint Checkpoint);
}
