using System.Security.Cryptography;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

// The parts the lane fetched, kept on local disk until the venue stops listing their session, so a retried poll,
// a correction's re-read and the settle fetch each part once. A part is kept under its name and the SHA-256 of its
// bytes, and read back only when the bytes still hash to that name: a lost or damaged part is simply fetched again.
// Nothing here is the record of a read: the capture ledger is.
public sealed class DelayedTradePartCache(string root)
{
    public static string DefaultRoot =>
        Path.Combine(Path.GetTempPath(), "equibles-delayed-trade-parts");

    public void Keep(string marketCode, DelayedTradePart part, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = PathOf(marketCode, part, Sha256(content));
        if (File.Exists(path))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    // The kept bytes of a part: those with the given hash, or with sha256 null any kept copy, or null when none
    // hashes to its name.
    public byte[] Read(string marketCode, DelayedTradePart part, string sha256 = null)
    {
        if (sha256 != null)
            return Verified(PathOf(marketCode, part, sha256), sha256);
        var directory = Path.GetDirectoryName(PathOf(marketCode, part, "0"))!;
        if (!Directory.Exists(directory))
            return null;
        foreach (var path in Directory.EnumerateFiles(directory, Safe(part.Name) + ".*"))
        {
            var kept = Path.GetFileName(path)[(part.Name.Length + 1)..];
            if (kept.Length == 64 && kept.All(char.IsAsciiHexDigitLower))
            {
                var content = Verified(path, kept);
                if (content != null)
                    return content;
            }
        }
        return null;
    }

    // Drops every kept session of the market but the ones named; the venue no longer serves the others anyway.
    public void Prune(string marketCode, IEnumerable<DateOnly> keep)
    {
        var market = Path.Combine(root, Safe(marketCode));
        if (!Directory.Exists(market))
            return;
        var kept = keep.Select(day => day.ToString("yyyyMMdd")).ToHashSet(StringComparer.Ordinal);
        foreach (
            var directory in Directory
                .EnumerateDirectories(market)
                .Where(directory => !kept.Contains(Path.GetFileName(directory)))
        )
            Directory.Delete(directory, recursive: true);
    }

    public static string Sha256(byte[] content) =>
        Convert.ToHexStringLower(SHA256.HashData(content));

    private static byte[] Verified(string path, string sha256)
    {
        if (!File.Exists(path))
            return null;
        var content = File.ReadAllBytes(path);
        return Sha256(content) == sha256 ? content : null;
    }

    private string PathOf(string marketCode, DelayedTradePart part, string sha256) =>
        Path.Combine(
            root,
            Safe(marketCode),
            part.Day.ToString("yyyyMMdd"),
            $"{Safe(part.Name)}.{Safe(sha256)}"
        );

    // Market codes, part names and hashes are the catalog's, the venue's and our own tokens; anything that could
    // leave the cache directory is refused rather than cleaned.
    private static string Safe(string token)
    {
        if (
            string.IsNullOrEmpty(token)
            || token.Contains('/')
            || token.Contains('\\')
            || token.Contains("..", StringComparison.Ordinal)
            || token.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
        )
            throw new ArgumentException($"'{token}' cannot name a cached part.");
        return token;
    }
}
