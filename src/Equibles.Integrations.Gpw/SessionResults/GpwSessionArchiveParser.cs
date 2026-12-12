using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Equibles.Core.Identity;
using Equibles.Integrations.DelayedTrades;
using HtmlAgilityPack;

namespace Equibles.Integrations.Gpw.SessionResults;

// The main market's session archive: one table of every share for one date, under a heading naming that date, or one
// instrument's every session under a heading naming the instrument. Polish numbers (space thousands, comma decimals); a page is read whole or refused, never in part.
public static partial class GpwSessionArchiveParser
{
    public const string NoSessionText = "Brak danych dla wybranych kryteriów.";

    // The exchange's short names are a few words at most; a longer cell is another column.
    internal const int MaxNameLength = 32;

    // Static fields initialise in order, so the shared columns come first.
    private static readonly string[] Columns =
    [
        "Kod ISIN",
        "Waluta",
        "Kurs otwarcia",
        "Kurs maksymalny",
        "Kurs minimalny",
        "Kurs zamknięcia",
        "Zmiana kursu %",
        "Wolumen obrotu (w szt.)",
        "Liczba transakcji",
        "Wartość obrotu (w tys.)",
    ];

    private static readonly string[] Header = ["Nazwa", .. Columns];

    // One instrument's history states the session date in place of the name.
    private static readonly string[] InstrumentHeader = ["Data sesji", .. Columns];

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    // The session's rows, or null for a date the exchange held no session on.
    public static List<SessionResultRow> Read(string html, DateOnly sessionDate)
    {
        var rows = Table(
            html,
            $"Archiwum notowań ({sessionDate.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)})",
            Header
        );
        // The bar repair reads a session by ISIN alone, so a row whose name cell is blank or is no short name keeps its
        // figures and states no name; only the retired-line lane needs one.
        return rows
            ?.Select(cells =>
                Row(cells, cells[0] is { Length: > 0 and <= MaxNameLength } name ? name : null)
            )
            .ToList();
    }

    // One instrument's whole history under its short name, oldest session first: every session the exchange listed it
    // on, traded or not. Empty when the exchange holds no instrument under the name.
    public static List<InstrumentSessionRow> ReadInstrument(string html, string name)
    {
        if (name is not { Length: > 0 and <= MaxNameLength } || name != name.Trim())
            throw new ArgumentException("A short instrument name is required.", nameof(name));
        var rows = Table(html, $"Archiwum notowań ({name})", InstrumentHeader);
        if (rows == null)
            return [];
        var results = new List<InstrumentSessionRow>(rows.Count);
        foreach (var cells in rows)
        {
            if (
                !DateOnly.TryParseExact(
                    cells[0],
                    "dd-MM-yyyy",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date
                )
            )
                throw new InvalidDataException(
                    "GPW instrument archive row has an unreadable date."
                );
            // The page sorts by date; a date out of order or twice is another page shape, never a series.
            if (results.Count > 0 && date <= results[^1].SessionDate)
                throw new InvalidDataException(
                    "GPW instrument archive rows are not in date order."
                );
            results.Add(new InstrumentSessionRow(date, Row(cells, name)));
        }
        return results;
    }

    // The archive section's table cells, row by row, or null for the section's no-data notice; any other shape, a
    // heading naming another date or instrument, or a body cut short is refused whole.
    private static List<List<string>> Table(string html, string heading, string[] header)
    {
        // The page closes its document after the table; a body cut short in transit would still parse as fewer rows.
        if (html == null || !html.TrimEnd().EndsWith("</html>", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GPW archive page is truncated.");
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var section = document.DocumentNode.SelectSingleNode(
            "//section[contains(concat(' ', normalize-space(@class), ' '), ' quotations-archive ')]"
        );
        if (section == null)
            throw new InvalidDataException("GPW archive page has changed shape.");
        if (Clean(section.SelectSingleNode(".//h1")?.InnerText) != heading)
            throw new InvalidDataException(
                "GPW archive page answers for another date or instrument."
            );

        var table = section.SelectSingleNode(".//table");
        if (table == null)
        {
            if (Clean(section.InnerText)?.Contains(NoSessionText, StringComparison.Ordinal) == true)
                return null;
            throw new InvalidDataException(
                "GPW archive page has neither a table nor a no-data notice."
            );
        }
        var stated = table.SelectNodes(".//th")?.Select(cell => Clean(cell.InnerText)).ToList();
        if (stated == null || !stated.SequenceEqual(header, StringComparer.Ordinal))
            throw new InvalidDataException("GPW archive table has changed shape.");
        var rows = table.SelectNodes(".//tr[td]");
        if (rows == null || rows.Count == 0)
            throw new InvalidDataException("GPW archive table has no row.");
        var cells = rows.Select(row =>
                row.SelectNodes("./td").Select(cell => Clean(cell.InnerText)).ToList()
            )
            .ToList();
        if (cells.Any(row => row.Count != header.Length))
            throw new InvalidDataException("GPW archive row has changed shape.");
        return cells;
    }

    // Both tables state the ISIN, the currency and the session's figures from their second column on.
    private static SessionResultRow Row(List<string> cells, string name)
    {
        var isin = cells[1];
        var currency = cells[2];
        if (
            !InternationalSecurityIdentifiers.IsValidIsin(isin)
            || currency is not { Length: 3 }
            || !currency.All(character => character is >= 'A' and <= 'Z')
        )
            throw new InvalidDataException("GPW archive row lacks a valid ISIN or a currency.");
        return new SessionResultRow(
            isin,
            currency,
            Price(cells[3]),
            Price(cells[4]),
            Price(cells[5]),
            Price(cells[6]),
            Change(cells[7]),
            Count(cells[8]),
            checked((int)Count(cells[9])),
            name
        );
    }

    private static decimal Price(string text)
    {
        var value = Number(text);
        if (value is not { } price || price < 0)
            throw new InvalidDataException("GPW session archive row has an unreadable price.");
        return price;
    }

    // A change the page leaves blank is unknown, never zero.
    private static decimal? Change(string text) =>
        text is null or "-" ? null
        : Number(text) is { } change ? change
        : throw new InvalidDataException("GPW session archive row has an unreadable change.");

    private static long Count(string text)
    {
        var digits = Digits(text);
        if (
            digits == null
            || !long.TryParse(
                digits,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var value
            )
        )
            throw new InvalidDataException("GPW session archive row has an unreadable count.");
        return value;
    }

    private static decimal? Number(string text)
    {
        var digits = Digits(text)?.Replace(',', '.');
        return
            digits != null
            && decimal.TryParse(
                digits,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var value
            )
            ? value
            : null;
    }

    // Thousands are grouped with a space, a no-break space or a narrow no-break space.
    private static string Digits(string text) =>
        text?.Replace(" ", "").Replace(" ", "").Replace(" ", "") is { Length: > 0 } digits
            ? digits
            : null;

    private static string Clean(string value)
    {
        if (value == null)
            return null;
        var text = Whitespace().Replace(WebUtility.HtmlDecode(value).Replace(' ', ' '), " ").Trim();
        return text.Length == 0 ? null : text;
    }
}
