using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Equibles.Core.Identity;
using Equibles.Integrations.DelayedTrades;
using HtmlAgilityPack;

namespace Equibles.Integrations.Gpw.SessionResults;

// The main market's session archive: one table of every share for one date, under a heading naming that date.
// Polish numbers (space thousands, comma decimals); a page is read whole or refused, never in part.
public static partial class GpwSessionArchiveParser
{
    public const string NoSessionText = "Brak danych dla wybranych kryteriów.";

    private static readonly string[] Header =
    [
        "Nazwa",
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

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    // The session's rows, or null for a date the exchange held no session on.
    public static List<SessionResultRow> Read(string html, DateOnly sessionDate)
    {
        // The page closes its document after the table; a body cut short in transit would still parse as fewer rows.
        if (html == null || !html.TrimEnd().EndsWith("</html>", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GPW session archive page is truncated.");
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var section = document.DocumentNode.SelectSingleNode(
            "//section[contains(concat(' ', normalize-space(@class), ' '), ' quotations-archive ')]"
        );
        if (section == null)
            throw new InvalidDataException("GPW session archive page has changed shape.");
        var heading = Clean(section.SelectSingleNode(".//h1")?.InnerText);
        var expected =
            $"Archiwum notowań ({sessionDate.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)})";
        if (heading != expected)
            throw new InvalidDataException("GPW session archive page answers for another date.");

        var table = section.SelectSingleNode(".//table");
        if (table == null)
        {
            if (Clean(section.InnerText)?.Contains(NoSessionText, StringComparison.Ordinal) == true)
                return null;
            throw new InvalidDataException(
                "GPW session archive page has neither a table nor a no-data notice."
            );
        }
        var header = table.SelectNodes(".//th")?.Select(cell => Clean(cell.InnerText)).ToList();
        if (header == null || !header.SequenceEqual(Header, StringComparer.Ordinal))
            throw new InvalidDataException("GPW session archive table has changed shape.");
        var rows = table.SelectNodes(".//tr[td]");
        if (rows == null || rows.Count == 0)
            throw new InvalidDataException("GPW session archive table has no row.");

        var results = new List<SessionResultRow>(rows.Count);
        foreach (var row in rows)
        {
            var cells = row.SelectNodes("./td").Select(cell => Clean(cell.InnerText)).ToList();
            if (cells.Count != Header.Length)
                throw new InvalidDataException("GPW session archive row has changed shape.");
            var isin = cells[1];
            var currency = cells[2];
            if (
                !InternationalSecurityIdentifiers.IsValidIsin(isin)
                || currency is not { Length: 3 }
                || !currency.All(character => character is >= 'A' and <= 'Z')
            )
                throw new InvalidDataException(
                    "GPW session archive row lacks a valid ISIN or currency."
                );
            results.Add(
                new SessionResultRow(
                    isin,
                    currency,
                    Price(cells[3]),
                    Price(cells[4]),
                    Price(cells[5]),
                    Price(cells[6]),
                    Change(cells[7]),
                    Count(cells[8]),
                    checked((int)Count(cells[9]))
                )
            );
        }
        return results;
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
