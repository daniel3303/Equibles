using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Equibles.CorporateActions.Data;

// The chart-feed source was stored under a provider's name. This release stores the new name, and its migration rewrote
// the stored rows; the release it replaces still writes the legacy name during a rollout, so those rows read as the
// chart feed too, until a later release rewrites them and drops the legacy read.
public static class ChartFeedSourceConversion
{
    public const string LegacyName = "Yahoo";

    public static ValueConverter<TEnum, string> For<TEnum>(TEnum chartFeed)
        where TEnum : struct, Enum =>
        new(value => value.ToString(), stored => Read(stored, chartFeed));

    // Unknown text reads as the enum's default, as the string conversion it replaces did.
    public static TEnum Read<TEnum>(string stored, TEnum chartFeed)
        where TEnum : struct, Enum =>
        stored == LegacyName ? chartFeed
        : Enum.TryParse<TEnum>(stored, ignoreCase: true, out var parsed) ? parsed
        : default;
}
