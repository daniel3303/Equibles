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
)
{
    /// <summary>When each member file's newest print was published, by source URL; empty when it was not recorded.</summary>
    public IReadOnlyDictionary<string, DateTime> LastPrints { get; init; } =
        new Dictionary<string, DateTime>();
}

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
    // Returns false without modifying disk when an existing valid whole snapshot would be replaced by a partial one,
    // or, where lastPrints is given, by an older copy of itself (IsOlder).
    public bool Keep(
        string marketCode,
        DateOnly sessionDate,
        DelayedTradeFile file,
        bool isWhole,
        int unreadCount
    ) => Keep(marketCode, sessionDate, file, isWhole, unreadCount, null);

    public bool Keep(
        string marketCode,
        DateOnly sessionDate,
        DelayedTradeFile file,
        bool isWhole,
        int unreadCount,
        IReadOnlyDictionary<string, DateTime> lastPrints
    ) =>
        KeepAt(
            SessionDirectory(marketCode, sessionDate),
            sessionDate,
            file,
            isWhole,
            unreadCount,
            lastPrints
        );

    internal static bool KeepAt(
        string directory,
        DateOnly sessionDate,
        DelayedTradeFile file,
        bool isWhole,
        int unreadCount,
        IReadOnlyDictionary<string, DateTime> lastPrints = null
    )
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Outcome != DelayedTradeFetchOutcome.Served || file.Content == null)
            throw new ArgumentException(
                "Only a served delayed-trade file with content can be kept.",
                nameof(file)
            );

        Directory.CreateDirectory(directory);
        var gate = DirectoryLocks.GetOrAdd(
            Path.GetFullPath(directory),
            _ => new SemaphoreSlim(1, 1)
        );
        gate.Wait();
        try
        {
            using var lockStream = AcquireLockFile(Path.Combine(directory, LockFileName));
            if (
                (!isWhole || lastPrints != null)
                && ReadDirectory(directory, sessionDate) is { IsWhole: true } kept
                && (!isWhole || IsOlder(lastPrints, kept))
            )
                return false;

            var primaryEntry = WriteMember(directory, file, lastPrints);
            var companionEntries = new List<MemberEntry>(file.Companions.Count);
            foreach (var companion in file.Companions)
                companionEntries.Add(WriteMember(directory, companion, lastPrints));

            var replaced = ReadManifest(directory);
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
            DropUnnamedContent(directory, manifest, replaced);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    // Bounds a session refreshed many times to two copies: a file goes once neither the manifest nor the one it replaced
    // names it, so a reader that opened the replaced manifest still finds its files.
    private static void DropUnnamedContent(
        string directory,
        SessionManifest manifest,
        SessionManifest replaced
    )
    {
        var named = new[] { manifest, replaced }
            .Where(kept => kept != null)
            .SelectMany(kept => (kept.Companions ?? []).Prepend(kept.Primary))
            .Select(member => member?.Sha256)
            .ToHashSet(StringComparer.Ordinal);
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(path);
                if (IsSha256(name) && !named.Contains(name))
                    File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The session is kept; its next replacement tries again.
        }
    }

    // A session's file only grows, corrections included, so a file whose newest print came earlier than the kept one's,
    // or that is gone beside it, is an older copy: the venue serves its files through caches.
    private static bool IsOlder(
        IReadOnlyDictionary<string, DateTime> lastPrints,
        KeptDelayedTradeSession kept
    ) =>
        kept.LastPrints.Any(member =>
            !lastPrints.TryGetValue(member.Key, out var last) || last < member.Value
        );

    // Reads a kept closing session back only when its manifest and every served member's bytes verify against
    // their recorded SHA-256 and length; any missing, corrupt or tampered file returns null.
    public KeptDelayedTradeSession Read(string marketCode, DateOnly sessionDate) =>
        ReadDirectory(SessionDirectory(marketCode, sessionDate), sessionDate);

    public bool HasWhole(string marketCode, DateOnly sessionDate) =>
        Read(marketCode, sessionDate)?.IsWhole == true;

    public bool HasSnapshot(string marketCode, DateOnly sessionDate) =>
        Read(marketCode, sessionDate) != null;

    // The session dates with a directory on disk, oldest first; whether a file of one reads back is not checked.
    public IReadOnlyList<DateOnly> Days(string marketCode) =>
        SessionDirectories(MarketDirectory(marketCode)).Select(entry => entry.Day).ToList();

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
    ) =>
        SessionDirectories(MarketDirectory(marketCode))
            .Where(entry => entry.Day < oldestKeptDay)
            .ToList();

    internal static List<(DateOnly Day, string Directory)> SessionDirectories(string market)
    {
        if (!Directory.Exists(market))
            return [];
        var sessions = new List<(DateOnly Day, string Directory)>();
        foreach (var directory in Directory.EnumerateDirectories(market))
        {
            if (
                DateOnly.TryParseExact(
                    Path.GetFileName(directory),
                    "yyyyMMdd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var day
                )
            )
                sessions.Add((day, directory));
        }
        return sessions.OrderBy(entry => entry.Day).ToList();
    }

    internal static KeptDelayedTradeSession ReadDirectory(string directory, DateOnly sessionDate)
    {
        var manifest = ReadManifest(directory);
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
        )
        {
            LastPrints = (manifest.Companions ?? [])
                .Prepend(manifest.Primary)
                .Where(member => member.LastPrintUtc != null)
                .ToDictionary(
                    member => member.SourceUrl,
                    member => member.LastPrintUtc.Value,
                    StringComparer.Ordinal
                ),
        };
    }

    private static SessionManifest ReadManifest(string directory)
    {
        var path = Path.Combine(directory, ManifestName);
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonSerializer.Deserialize<SessionManifest>(
                File.ReadAllBytes(path),
                JsonOptions
            );
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Whether a file was kept in the directory to the end, its manifest being written last; its bytes are not checked.
    internal static bool HasManifest(string directory) =>
        File.Exists(Path.Combine(directory, ManifestName));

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

    private static MemberEntry WriteMember(
        string directory,
        DelayedTradeFile member,
        IReadOnlyDictionary<string, DateTime> lastPrints
    )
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
            DateTime.SpecifyKind(member.FetchedAtUtc, DateTimeKind.Utc),
            lastPrints?.TryGetValue(member.SourceUrl, out var last) == true
                ? DateTime.SpecifyKind(last, DateTimeKind.Utc)
                : null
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

    private string MarketDirectory(string marketCode) =>
        Path.Combine(root, SubtreeName, Safe(marketCode));

    private string SessionDirectory(string marketCode, DateOnly sessionDate) =>
        Path.Combine(MarketDirectory(marketCode), sessionDate.ToString("yyyyMMdd"));

    private static bool IsSha256(string token) =>
        token is { Length: 64 } && token.All(char.IsAsciiHexDigitLower);

    internal static string Safe(string token)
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
        DateTime FetchedAtUtc,
        DateTime? LastPrintUtc = null
    );
}
