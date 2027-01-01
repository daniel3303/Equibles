namespace Equibles.Fred.Data;

public static class ForwardFigureCutoff
{
    private static readonly TimeZoneInfo UsEastern = TimeZoneInfo.FindSystemTimeZoneById(
        "America/New_York"
    );
    private static readonly TimeZoneInfo Toronto = TimeZoneInfo.FindSystemTimeZoneById(
        "America/Toronto"
    );

    public static bool IsBefore(
        DateOnly publishedOn,
        DateTimeOffset readAt,
        DateOnly announcementDate,
        string countryCode
    )
    {
        var zone = countryCode switch
        {
            "US" => UsEastern,
            "CA" => Toronto,
            _ => TimeZoneInfo.Utc,
        };
        var localReadDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(readAt, zone).DateTime);
        return publishedOn < announcementDate && localReadDate < announcementDate;
    }
}
