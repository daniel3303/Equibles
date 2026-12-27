using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>One split of the share series a number belongs to, however many rows record it.</summary>
/// <param name="Ratio">New shares for each old one; null when it is not known.</param>
/// <param name="IsConfirmed">The company's own share counts moved by it.</param>
public sealed record LateCusipSplitEvent(DateOnly EffectiveDate, decimal? Ratio, bool IsConfirmed)
{
    /// <summary>A digest that is equal for the same events in any order.</summary>
    public static string Digest(IEnumerable<LateCusipSplitEvent> events)
    {
        var lines = events
            .Select(split =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{split.EffectiveDate:yyyy-MM-dd} {split.Ratio:G29} {split.IsConfirmed}"
                )
            )
            .Order(StringComparer.Ordinal);
        return Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))
        );
    }
}
