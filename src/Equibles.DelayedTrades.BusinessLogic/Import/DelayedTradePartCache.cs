using System.Security.Cryptography;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

// The parts the intraday poll read, kept on local disk until their session is settled, so the settle and a
// correction's re-read fetch only the parts the poll never read. A minute's part never changes once published;
// a kept part is still used only when its bytes hash to what the capture ledger recorded for it, and a lost or
// damaged one is simply fetched again. Nothing here is the record of a read: the capture ledger is.
public sealed class DelayedTradePartCache(string root)
{
    public static string DefaultRoot =>
        Path.Combine(Path.GetTempPath(), "equibles-delayed-trade-parts");

    public void Keep(string marketCode, DelayedTradePart part, byte[] content)
    {
        var path = PathOf(marketCode, part.Day, part.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    // The kept bytes of a part, or null when none are kept or they do not hash to the recorded read.
    public byte[] Read(string marketCode, DelayedTradePart part, string sha256)
    {
        if (string.IsNullOrEmpty(sha256))
            return null;
        var path = PathOf(marketCode, part.Day, part.Name);
        if (!File.Exists(path))
            return null;
        var content = File.ReadAllBytes(path);
        return Convert.ToHexStringLower(SHA256.HashData(content)) == sha256 ? content : null;
    }

    // Drops every kept session of the market but the ones named; the venue no longer serves the others anyway.
    public void Prune(string marketCode, IEnumerable<DateOnly> keep)
    {
        var market = Path.Combine(root, Safe(marketCode));
        if (!Directory.Exists(market))
            return;
        var kept = keep.Select(day => day.ToString("yyyyMMdd")).ToHashSet(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(market))
            if (!kept.Contains(Path.GetFileName(directory)))
                Directory.Delete(directory, recursive: true);
    }

    private string PathOf(string marketCode, DateOnly day, string partName) =>
        Path.Combine(root, Safe(marketCode), day.ToString("yyyyMMdd"), Safe(partName));

    // Market codes and part names are the catalog's and the venue's own tokens; anything that could leave the
    // cache directory is refused rather than cleaned.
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
