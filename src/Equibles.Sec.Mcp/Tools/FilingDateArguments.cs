using System.Globalization;
using Equibles.Mcp.Helpers;

namespace Equibles.Sec.Mcp.Tools;

/// <summary>
/// Reads the optional fromDate/toDate filing-date arguments the offering tools share, so each
/// rejects a malformed or inverted range with the same sentence.
/// </summary>
internal static class FilingDateArguments
{
    public static string TryParse(
        string fromDate,
        string toDate,
        out DateOnly? fromDay,
        out DateOnly? toDay
    )
    {
        fromDay = null;
        toDay = null;

        if (!string.IsNullOrWhiteSpace(fromDate))
        {
            if (!McpOutput.TryParseDate(fromDate, out var from))
                return McpOutput.InvalidArgument("fromDate", fromDate, "yyyy-MM-dd");
            fromDay = DateOnly.FromDateTime(from);
        }

        if (!string.IsNullOrWhiteSpace(toDate))
        {
            if (!McpOutput.TryParseDate(toDate, out var to))
                return McpOutput.InvalidArgument("toDate", toDate, "yyyy-MM-dd");
            toDay = DateOnly.FromDateTime(to);
        }

        if (fromDay is { } parsedFrom && toDay is { } parsedTo && parsedFrom > parsedTo)
            return "fromDate must be on or before toDate.";

        return null;
    }

    public static string Describe(DateOnly? fromDay, DateOnly? toDay) =>
        $"fromDate={Format(fromDay)}, toDate={Format(toDay)}";

    private static string Format(DateOnly? day) =>
        day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unbounded";
}
