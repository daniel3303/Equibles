using System.Globalization;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>
/// Whether a request asks for a date or period the line that replaced another cannot speak for, by its arguments' names,
/// which the MCP tools and the REST API share. A range is refused by where it ends: one that reaches the replacement reads
/// the new line, and the notice states the boundary. A fiscal period names no date here, so any is refused.
/// </summary>
public static class ReplacedListingPeriod
{
    /// <summary>Where a range or a feed starts: it can only be too early, which the notice covers.</summary>
    public static readonly IReadOnlySet<string> Starts = Names(
        "startDate",
        "startTime",
        "fromDate",
        "from",
        "since",
        "updatedSince",
        "announcedFrom"
    );

    /// <summary>The one date a read is about, or the last one of its range.</summary>
    public static readonly IReadOnlySet<string> Dates = Names(
        "endDate",
        "endTime",
        "toDate",
        "to",
        "until",
        "announcedTo",
        "asOf",
        "date",
        "reportDate",
        "periodEnd",
        "expiration"
    );

    /// <summary>A period without a date of its own.</summary>
    public static readonly IReadOnlySet<string> Periods = Names(
        "period",
        "year",
        "quarter",
        "month",
        "fiscalYear",
        "fiscalQuarter",
        "fiscalPeriod"
    );

    public static bool IsBefore(
        DateOnly replacedOn,
        IEnumerable<KeyValuePair<string, string>> arguments
    ) =>
        arguments.Any(argument =>
            !string.IsNullOrWhiteSpace(argument.Value)
            && !Starts.Contains(argument.Key)
            && (
                Periods.Contains(argument.Key)
                || (
                    TryDate(argument.Value, out var date)
                        ? date < replacedOn
                        : Dates.Contains(argument.Key)
                )
            )
        );

    // An argument not named above is held to the same date when it states one, so a new one is never read past it.
    private static bool TryDate(string value, out DateOnly date)
    {
        var text = value.Trim();
        return DateOnly.TryParseExact(
            text.Length > 10 && text[10] is 'T' or ' ' ? text[..10] : text,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date
        );
    }

    private static IReadOnlySet<string> Names(params string[] names) =>
        names.ToHashSet(StringComparer.OrdinalIgnoreCase);
}
