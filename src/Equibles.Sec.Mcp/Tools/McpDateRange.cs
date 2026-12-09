using Equibles.Mcp.Helpers;

namespace Equibles.Sec.Mcp.Tools;

/// <summary>An optional filing-date range from two ISO arguments, or the message that rejects them.</summary>
internal sealed record McpDateRange(DateOnly? From, DateOnly? To, string Error)
{
    internal static McpDateRange Parse(string fromDate, string toDate)
    {
        DateOnly? from = null;
        DateOnly? to = null;
        if (!string.IsNullOrWhiteSpace(fromDate))
        {
            if (!McpOutput.TryParseDate(fromDate, out var parsed))
                return new McpDateRange(
                    null,
                    null,
                    McpOutput.InvalidArgument("fromDate", fromDate, "yyyy-MM-dd")
                );
            from = DateOnly.FromDateTime(parsed);
        }

        if (!string.IsNullOrWhiteSpace(toDate))
        {
            if (!McpOutput.TryParseDate(toDate, out var parsed))
                return new McpDateRange(
                    null,
                    null,
                    McpOutput.InvalidArgument("toDate", toDate, "yyyy-MM-dd")
                );
            to = DateOnly.FromDateTime(parsed);
        }

        return from > to
            ? new McpDateRange(null, null, "fromDate must be on or before toDate.")
            : new McpDateRange(from, to, null);
    }
}
