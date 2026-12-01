using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Equibles.CorporateActions.Data;

// The chart-feed source was stored under a provider's name. Running releases parse the stored text, so the rename
// spans releases: this one keeps writing the legacy name and reads both, until every running release reads the new one.
public static class ChartFeedSourceConversion
{
    public const string LegacyName = "Yahoo";

    public static ValueConverter<TEnum, string> For<TEnum>(TEnum chartFeed)
        where TEnum : struct, Enum =>
        new(value => Write(value, chartFeed), stored => Read(stored, chartFeed));

    public static string Write<TEnum>(TEnum value, TEnum chartFeed)
        where TEnum : struct, Enum =>
        EqualityComparer<TEnum>.Default.Equals(value, chartFeed) ? LegacyName : value.ToString();

    // Unknown text reads as the enum's default, as the string conversion it replaces did.
    public static TEnum Read<TEnum>(string stored, TEnum chartFeed)
        where TEnum : struct, Enum =>
        stored == LegacyName ? chartFeed
        : Enum.TryParse<TEnum>(stored, ignoreCase: true, out var parsed) ? parsed
        : default;
}
