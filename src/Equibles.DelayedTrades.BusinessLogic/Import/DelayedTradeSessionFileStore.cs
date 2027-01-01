using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

public sealed record KeptDelayedTradeSession(
    DelayedTradeFile File,
    DateOnly SessionDate,
    bool IsWhole,
    int UnreadCount
);

// Closing-session files kept on local disk under an isolated subtree of the part cache so a stale or skipped
// venue previous-session file can still be settled without re-fetching. Each served member's bytes are stored
// under their SHA-256 and session.json is swapped last under a per-session lock, so concurrent writers cannot
// let a partial snapshot replace a whole one and corrupt member files recover on recapture.
public sealed class DelayedTradeSessionFileStore(string root)
{
    private const string SubtreeName = "closing-sessions";
    private const string ManifestName = "session.json";
    private const string LockFileName = ".session.lock";
    private static readonly TimeSpan LockAcquireTimeout = TimeSpan.FromSeconds(5);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DirectoryLocks = new(
        StringComparer.Ordinal
    );

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static string DefaultRoot => DelayedTradePartCache.DefaultRoot;

    // Keeps the resolved closing-session file and its companions under (marketCode, sessionDate).
    // Returns false without modifying disk when an existing valid whole snapshot would be replaced by a partial one.
    public bool Keep(
        string marketCode,
        DateOnly sessionDate,
        DelayedTradeFile file,
        bool isWhole,
        int unreadCount
    )
    {
        ArgumentNullException.ThrowIfNull(file);
        var safeMarket = Safe(marketCode);
        if (file.Outcome != DelayedTradeFetchOutcome.Served || file.Content == null)
            throw new ArgumentException(
                "Only a served delayed-trade file with content can be kept.",
                nameof(file)
            );

        var directory = SessionDirectory(safeMarket, sessionDate);
        Directory.CreateDirectory(directory);
        var gate = DirectoryLocks.GetOrAdd(
            Path.GetFullPath(directory),
            _ => new SemaphoreSlim(1, 1)
        );
        gate.Wait();
        try
        {
            using var lockStream = AcquireLockFile(Path.Combine(directory, LockFileName));
            if (!isWhole && ReadDirectory(directory, sessionDate) is { IsWhole: true })
                return false;

            var primaryEntry = WriteMember(directory, file);
            var companionEntries = new List<MemberEntry>(file.Companions.Count);
            foreach (var companion in file.Companions)
                companionEntries.Add(WriteMember(directory, companion));

            var manifest = new SessionManifest(
                sessionDate,
                isWhole,
                Math.Max(0, unreadCount),
                primaryEntry,
                companionEntries
            );
            var manifestPath = Path.Combine(directory, ManifestName);
            var temporary = $"{manifestPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(
                    temporary,
                    JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions)
                );
                File.Move(temporary, manifestPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    // Reads a kept closing session back only when its manifest and every served member's bytes verify against
    // their recorded SHA-256 and length; any missing, corrupt or tampered file returns null.
    public KeptDelayedTradeSession Read(string marketCode, DateOnly sessionDate) =>
        ReadDirectory(SessionDirectory(Safe(marketCode), sessionDate), sessionDate);

    public bool HasWhole(string marketCode, DateOnly sessionDate) =>
        Read(marketCode, sessionDate)?.IsWhole == true;

    public bool HasSnapshot(string marketCode, DateOnly sessionDate) =>
        Read(marketCode, sessionDate) != null;

    // Drops kept session directories older than oldestKeptDay and returns the pruned session dates, oldest first.
    public IReadOnlyList<DateOnly> Prune(string marketCode, DateOnly oldestKeptDay)
    {
        var expired = ExpiredDirectories(marketCode, oldestKeptDay);
        foreach (var (_, directory) in expired)
            Directory.Delete(directory, recursive: true);
        return expired.Select(entry => entry.Day).ToList();
    }

    // The session dates Prune would drop, oldest first.
    public IReadOnlyList<DateOnly> Expired(string marketCode, DateOnly oldestKeptDay) =>
        ExpiredDirectories(marketCode, oldestKeptDay).Select(entry => entry.Day).ToList();

    private List<(DateOnly Day, string Directory)> ExpiredDirectories(
        string marketCode,
        DateOnly oldestKeptDay
    )
    {
        var market = Path.Combine(root, SubtreeName, Safe(marketCode));
        if (!Directory.Exists(market))
            return [];
        var expired = new List<(DateOnly Day, string Directory)>();
        foreach (var directory in Directory.EnumerateDirectories(market))
        {
            var name = Path.GetFileName(directory);
            if (
                !DateOnly.TryParseExact(
                    name,
                    "yyyyMMdd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var day
                )
                || day >= oldestKeptDay
            )
                continue;
            expired.Add((day, directory));
        }
        return expired.OrderBy(entry => entry.Day).ToList();
    }

    private static KeptDelayedTradeSession ReadDirectory(string directory, DateOnly sessionDate)
    {
        var manifestPath = Path.Combine(directory, ManifestName);
        if (!File.Exists(manifestPath))
            return null;
        SessionManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<SessionManifest>(
                File.ReadAllBytes(manifestPath),
                JsonOptions
            );
        }
        catch (JsonException)
        {
            return null;
        }
        if (
            manifest == null
            || manifest.SessionDate != sessionDate
            || manifest.Primary == null
            || manifest.Primary.Outcome != DelayedTradeFetchOutcome.Served
        )
            return null;

        var primary = ReadMember(directory, manifest.Primary);
        if (primary == null)
            return null;

        var companions = new List<DelayedTradeFile>(manifest.Companions?.Count ?? 0);
        if (manifest.Companions != null)
        {
            foreach (var entry in manifest.Companions)
            {
                var companion = ReadMember(directory, entry);
                if (companion == null)
                    return null;
                companions.Add(companion);
            }
        }
        return new KeptDelayedTradeSession(
            primary with
            {
                Companions = companions,
            },
            manifest.SessionDate,
            manifest.IsWhole,
            manifest.UnreadCount
        );
    }

    private static FileStream AcquireLockFile(string lockPath)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None
                );
            }
            catch (IOException) when (watch.Elapsed < LockAcquireTimeout)
            {
                Thread.Sleep(15);
            }
        }
    }

    private static MemberEntry WriteMember(string directory, DelayedTradeFile member)
    {
        string sha = null;
        long bytes = member.Bytes;
        if (member.Outcome == DelayedTradeFetchOutcome.Served && member.Content != null)
        {
            sha = DelayedTradePartCache.Sha256(member.Content);
            bytes = member.Content.Length;
            var contentPath = Path.Combine(directory, Safe(sha));
            if (!HasValidContent(contentPath, sha, bytes))
            {
                var temporary = $"{contentPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(temporary, member.Content);
                    File.Move(temporary, contentPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
            }
        }
        else
        {
            sha = member.Sha256;
        }
        return new MemberEntry(
            member.SourceKey,
            member.LocationCode,
            member.Window,
            member.Outcome,
            member.SourceUrl,
            member.TermsUrl,
            sha,
            bytes,
            DateTime.SpecifyKind(member.FetchedAtUtc, DateTimeKind.Utc)
        );
    }

    private static bool HasValidContent(string path, string expectedSha, long expectedBytes)
    {
        if (!File.Exists(path))
            return false;
        var existing = File.ReadAllBytes(path);
        return existing.Length == expectedBytes
            && DelayedTradePartCache.Sha256(existing) == expectedSha;
    }

    private static DelayedTradeFile ReadMember(string directory, MemberEntry entry)
    {
        if (entry == null || string.IsNullOrEmpty(entry.SourceUrl))
            return null;
        byte[] content = null;
        if (entry.Outcome == DelayedTradeFetchOutcome.Served)
        {
            if (!IsSha256(entry.Sha256))
                return null;
            var contentPath = Path.Combine(directory, entry.Sha256);
            if (!File.Exists(contentPath))
                return null;
            content = File.ReadAllBytes(contentPath);
            if (
                content.Length != entry.Bytes
                || DelayedTradePartCache.Sha256(content) != entry.Sha256
            )
                return null;
        }
        return new DelayedTradeFile(
            entry.SourceKey,
            entry.LocationCode,
            entry.Window,
            entry.Outcome,
            entry.SourceUrl,
            entry.TermsUrl,
            entry.Sha256,
            entry.Bytes,
            DateTime.SpecifyKind(entry.FetchedAtUtc, DateTimeKind.Utc),
            content
        );
    }

    private string SessionDirectory(string safeMarket, DateOnly sessionDate) =>
        Path.Combine(root, SubtreeName, safeMarket, sessionDate.ToString("yyyyMMdd"));

    private static bool IsSha256(string token) =>
        token is { Length: 64 } && token.All(char.IsAsciiHexDigitLower);

    private static string Safe(string token)
    {
        if (
            string.IsNullOrEmpty(token)
            || token.Contains('/')
            || token.Contains('\\')
            || token.Contains("..", StringComparison.Ordinal)
            || token.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
        )
            throw new ArgumentException($"'{token}' cannot name a closing session.");
        return token;
    }

    private sealed record SessionManifest(
        DateOnly SessionDate,
        bool IsWhole,
        int UnreadCount,
        MemberEntry Primary,
        List<MemberEntry> Companions
    );

    private sealed record MemberEntry(
        string SourceKey,
        string LocationCode,
        DelayedTradeWindow Window,
        DelayedTradeFetchOutcome Outcome,
        string SourceUrl,
        string TermsUrl,
        string Sha256,
        long Bytes,
        DateTime FetchedAtUtc
    );
}
