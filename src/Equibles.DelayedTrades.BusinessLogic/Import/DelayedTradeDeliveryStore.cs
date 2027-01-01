using System.Text;
using Equibles.DelayedTrades.Data.Models;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

// The files settled sessions were derived from, kept beside the closing sessions until every sink took them, so a
// delivery that failed or was cut short is made again from disk. A session's directory holds one version per derived
// file, named by the hash and unread count its daily marker records: a file is only ever delivered for the marker that
// names it, and a derivation that never reached its marker displaces nothing. A session's files are read and changed only
// under its settle lock.
public sealed class DelayedTradeDeliveryStore(string root)
{
    private const string SubtreeName = "sink-deliveries";
    private const string TakenSuffix = ".taken";

    // Keeps the file a marker is about to name, owed to every sink. Of the session's other versions only the one the
    // standing marker names stays, so a session never holds more than two.
    public void Keep(
        string marketCode,
        DateOnly sessionDate,
        DelayedTradeFile file,
        int unreadCount,
        DelayedTradeImportPartition standing
    )
    {
        var version = DelayedTradeSessionFileStore.Safe(Version(file.SessionSha256, unreadCount));
        var directory = Path.Join(SessionDirectory(marketCode, sessionDate), version);
        if (Directory.Exists(directory))
            foreach (var taken in Directory.GetFiles(directory, $"*{TakenSuffix}"))
                File.Delete(taken);
        DelayedTradeSessionFileStore.KeepAt(
            directory,
            sessionDate,
            file,
            isWhole: unreadCount == 0,
            unreadCount
        );
        foreach (var other in Directory.GetDirectories(SessionDirectory(marketCode, sessionDate)))
        {
            var name = Path.GetFileName(other);
            if (name != version && (standing == null || name != Version(standing)))
                Directory.Delete(other, recursive: true);
        }
    }

    // Whether the marker's own file is kept, still owed to a sink; its bytes are checked only by Read.
    public bool Holds(string marketCode, DelayedTradeImportPartition marker) =>
        DelayedTradeSessionFileStore.HasManifest(VersionDirectory(marketCode, marker));

    // The marker's own file, or null when nothing kept verifies as the bytes and completeness the marker records.
    public KeptDelayedTradeSession Read(string marketCode, DelayedTradeImportPartition marker)
    {
        var kept = DelayedTradeSessionFileStore.ReadDirectory(
            VersionDirectory(marketCode, marker),
            marker.PartitionDate
        );
        return
            kept != null
            && kept.File.SessionSha256 == marker.FileSha256
            && kept.UnreadCount == marker.UnreadFileCount
            ? kept
            : null;
    }

    // The sinks that already took the marker's file, by SinkKey.
    public HashSet<string> Taken(string marketCode, DelayedTradeImportPartition marker)
    {
        var directory = VersionDirectory(marketCode, marker);
        return Directory.Exists(directory)
            ? Directory
                .GetFiles(directory, $"*{TakenSuffix}")
                .Select(Path.GetFileNameWithoutExtension)
                .ToHashSet(StringComparer.Ordinal)
            : [];
    }

    public void MarkTaken(
        string marketCode,
        DelayedTradeImportPartition marker,
        IEnumerable<string> sinkKeys
    )
    {
        var directory = VersionDirectory(marketCode, marker);
        foreach (var key in sinkKeys)
        {
            var name = DelayedTradeSessionFileStore.Safe(key) + TakenSuffix;
            File.WriteAllBytes(Path.Join(directory, name), []);
        }
    }

    // The sessions with a kept file, oldest first.
    public IReadOnlyList<DateOnly> Days(string marketCode) =>
        DelayedTradeSessionFileStore
            .SessionDirectories(MarketDirectory(marketCode))
            .Select(entry => entry.Day)
            .ToList();

    // Drops the marker's own file alone.
    public void DropVersion(string marketCode, DelayedTradeImportPartition marker)
    {
        var directory = VersionDirectory(marketCode, marker);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        var session = SessionDirectory(marketCode, marker.PartitionDate);
        if (Directory.Exists(session) && !Directory.EnumerateFileSystemEntries(session).Any())
            Directory.Delete(session);
    }

    public void Drop(string marketCode, DateOnly sessionDate)
    {
        var directory = SessionDirectory(marketCode, sessionDate);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    // A sink type's name as a file name: a generic or nested type's own name may not be one.
    public static string SinkKey(IDelayedTradeSessionSink sink) =>
        DelayedTradePartCache.Sha256(Encoding.UTF8.GetBytes(sink.GetType().FullName!));

    private static string Version(DelayedTradeImportPartition marker) =>
        Version(marker.FileSha256, marker.UnreadFileCount);

    private static string Version(string sessionSha256, int unreadCount) =>
        $"{sessionSha256}-{unreadCount}";

    private string MarketDirectory(string marketCode) =>
        Path.Join(root, SubtreeName, DelayedTradeSessionFileStore.Safe(marketCode));

    private string SessionDirectory(string marketCode, DateOnly sessionDate) =>
        Path.Join(MarketDirectory(marketCode), sessionDate.ToString("yyyyMMdd"));

    private string VersionDirectory(string marketCode, DelayedTradeImportPartition marker) =>
        Path.Join(
            SessionDirectory(marketCode, marker.PartitionDate),
            DelayedTradeSessionFileStore.Safe(Version(marker))
        );
}
