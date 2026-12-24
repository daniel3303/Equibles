using System.Security.Cryptography;
using System.Text;

namespace Equibles.Finra.Data.Models;

public static class FinraDailyListScope
{
    public const string Dataset = "otcMarket/otcDailyList";
    public static string Archive { get; } = Hash($"{Dataset}:unfiltered");

    public static string Connected(string seed) => Hash($"{Dataset}:connected:{seed}");

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
