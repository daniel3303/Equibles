using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Core.Calendars;

namespace Equibles.Sec.BusinessLogic;

// Reads facts EDGAR stamps in a full submission's SEC-HEADER, the authority for when a filing became public.
public static class SecSubmissionHeader
{
    // EDGAR writes ACCEPTANCE-DATETIME as an Eastern wall-clock yyyyMMddHHmmss; returns it in UTC, or
    // null when the header lacks a valid stamp. Only the header is read, so a quoted tag in a body never counts.
    public static DateTime? AcceptedAt(string submission)
    {
        var headerEnd =
            submission?.IndexOf("</SEC-HEADER>", StringComparison.OrdinalIgnoreCase) ?? -1;
        if (headerEnd < 0)
            return null;

        if (
            !SecSgmlEnvelope.TryGetTagValue(
                submission[..headerEnd],
                "ACCEPTANCE-DATETIME",
                out var stamp
            )
            || !DateTime.TryParseExact(
                stamp,
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var eastern
            )
            || UsMarketCalendar.EasternTimeZone.IsInvalidTime(eastern)
        )
            return null;

        return TimeZoneInfo.ConvertTimeToUtc(eastern, UsMarketCalendar.EasternTimeZone);
    }

    // The offering's SEC file number (e.g. "020-37538") from either header spelling: the tagged
    // .hdr.sgml (<FILE-NUMBER>) or a full submission's text header ("SEC FILE NUMBER:"). Only the
    // header is read; null when it states none.
    public static string FileNumber(string header)
    {
        if (string.IsNullOrEmpty(header))
            return null;

        var headerEnd = header.IndexOf("</SEC-HEADER>", StringComparison.OrdinalIgnoreCase);
        var block = headerEnd < 0 ? header : header[..headerEnd];

        if (SecSgmlEnvelope.TryGetTagValue(block, "FILE-NUMBER", out var tagged))
            return ValidFileNumber(tagged);

        var match = TextFileNumber.Match(block);
        return match.Success ? ValidFileNumber(match.Groups[1].Value) : null;
    }

    private static readonly Regex TextFileNumber = new(
        @"SEC FILE NUMBER:\s*(\S+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private static readonly Regex FileNumberShape = new(
        @"^\d{2,3}-\d{3,8}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private static string ValidFileNumber(string value) =>
        FileNumberShape.IsMatch(value) ? value : null;
}
