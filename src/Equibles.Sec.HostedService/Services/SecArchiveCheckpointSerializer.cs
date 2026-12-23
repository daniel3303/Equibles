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

    /// <summary>
    /// <paramref name="replayAfter"/> is the last accession whose pending notification was tried in
    /// the current pass, null between passes.
    /// </summary>
    public static string Serialize(SecArchiveCheckpoint checkpoint, string replayAfter = null) =>
        JsonSerializer.Serialize(new Envelope(CurrentVersion, checkpoint, replayAfter), Options);

    public static SecArchiveCheckpoint Deserialize(string text) => Deserialize(text, out _);

    public static SecArchiveCheckpoint Deserialize(string text, out string replayAfter)
    {
        replayAfter = null;
        if (string.IsNullOrEmpty(text))
            return null;
        using var document = JsonDocument.Parse(text);
        if (
            !document.RootElement.TryGetProperty(nameof(Envelope.Version), out var version)
            || version.GetInt32() != CurrentVersion
        )
            return null;
        var saved = document.RootElement.Deserialize<Envelope>(Options);
        replayAfter = saved.ReplayAfter;
        return saved.Checkpoint;
    }

    private sealed record Envelope(
        int Version,
        SecArchiveCheckpoint Checkpoint,
        string ReplayAfter
    );
}
