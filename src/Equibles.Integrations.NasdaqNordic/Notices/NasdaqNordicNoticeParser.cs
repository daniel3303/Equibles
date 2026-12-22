using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Equibles.Integrations.NasdaqNordic.Notices;

// Reads the two documents the publisher serves. A document without the parts that make it a search reply or a notice is
// refused whole, so an error page is asked for again instead of being kept as a notice that states nothing.
public static partial class NasdaqNordicNoticeParser
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // The search and the page both state the publisher's clock, always Central European.
    private static readonly TimeZoneInfo Clock = TimeZoneInfo.FindSystemTimeZoneById(
        "Europe/Stockholm"
    );
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

    // An item that names no notice is counted, not refused: refusing the reply over it would lose the items beside it.
    // Every search asked here has thousands of notices, so a reply that counts none is refused as well.
    public static NasdaqNordicNoticeSearchReply ReadSearch(string json)
    {
        NasdaqNordicNoticeSearchDocument document;
        try
        {
            document = JsonSerializer.Deserialize<NasdaqNordicNoticeSearchDocument>(
                json ?? "",
                Json
            );
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Nasdaq notice search is not JSON.", exception);
        }
        if (document?.Results?.Item is not { } entries || document.Count is not > 0)
            throw new InvalidDataException("Nasdaq notice search has changed shape.");
        var items = entries.Select(Item).Where(item => item != null).ToList();
        if (items.Count == 0 && entries.Count > 0)
            throw new InvalidDataException("Nasdaq notice search has changed shape.");
        return new NasdaqNordicNoticeSearchReply(items, entries.Count - items.Count);
    }

    public static NasdaqNordicNoticePage ReadPage(string html)
    {
        using var document = new HtmlParser().ParseDocument(html ?? "");
        var disclosureId = document
            .QuerySelector("meta[name=disclosureId]")
            ?.GetAttribute("content")
            ?.Trim();
        var source = Line(document.QuerySelector("#view-company-name")?.TextContent);
        var headline = Line(document.QuerySelector("#view-headline")?.TextContent);
        var body = document.QuerySelector("#view-body");
        if (
            string.IsNullOrEmpty(disclosureId)
            || string.IsNullOrEmpty(source)
            || string.IsNullOrEmpty(headline)
            || body == null
        )
            throw new InvalidDataException("Nasdaq notice page has changed shape.");
        var text = new StringBuilder();
        Append(body, text, inCell: false);
        return new NasdaqNordicNoticePage
        {
            DisclosureId = disclosureId,
            Source = source,
            Headline = headline,
            PublishedAt = PublishedAt(document.QuerySelector("#view-published")?.TextContent),
            Text = Lines(text.ToString()),
        };
    }

    // English is asked for wherever the notice has it: only its recorded English statements are read.
    private static NasdaqNordicNoticeItem Item(NasdaqNordicNoticeSearchDocument.Entry entry)
    {
        if (
            entry?.DisclosureId is not { } id
            || !DateTime.TryParseExact(
                entry.Published,
                TimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var published
            )
            || Clock.IsInvalidTime(published)
        )
            return null;
        var language = entry.Languages?.Contains("en") == true ? "en" : entry.Language;
        return NasdaqNordicNoticeAddress.For(id, language) is not { } address
            ? null
            : new NasdaqNordicNoticeItem
            {
                Address = address,
                Title = Line(entry.Headline),
                Market = Line(entry.Market),
                Publisher = Line(entry.Company),
                Category = Line(entry.CnsCategory),
                PublishedAt = TimeZoneInfo.ConvertTimeToUtc(published, Clock),
            };
    }

    // A cell's own paragraphs join into one value, so a label and its fact stay on one line whichever way the notice
    // lays its table out.
    private static void Append(INode node, StringBuilder text, bool inCell)
    {
        if (node is IText data)
        {
            text.Append(Whitespace().Replace(Invisible().Replace(data.Data, ""), " "));
            return;
        }
        if (node is not IElement element || element.LocalName is "script" or "style")
            return;
        var separator = inCell ? ' ' : '\n';
        var isCell = element.LocalName is "td" or "th";
        if (isCell)
            text.Append(inCell || element.PreviousElementSibling == null ? ' ' : '\t');
        else if (IsBlock(element.LocalName))
            text.Append(separator);
        foreach (var child in element.ChildNodes)
        {
            Append(child, text, inCell || isCell);
        }
        if (!isCell && IsBlock(element.LocalName))
            text.Append(separator);
    }

    private static bool IsBlock(string name) =>
        name
            is "address"
                or "article"
                or "blockquote"
                or "br"
                or "dd"
                or "div"
                or "dl"
                or "dt"
                or "h1"
                or "h2"
                or "h3"
                or "h4"
                or "h5"
                or "h6"
                or "hr"
                or "li"
                or "ol"
                or "p"
                or "pre"
                or "section"
                or "table"
                or "tr"
                or "ul";

    private static string Lines(string text) =>
        string.Join(
            '\n',
            text.Split('\n')
                .Select(line => string.Join('\t', line.Split('\t').Select(Line)))
                .Where(line => line.Trim().Length > 0)
        );

    private static string Line(string text) =>
        text == null ? null : Whitespace().Replace(Invisible().Replace(text, ""), " ").Trim();

    // The publisher's calendar day of a moment.
    internal static DateOnly PublishersDay(DateTime utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, Clock));

    // The page states its zone beside the time ("2026-12-22 10:44:18 CET").
    private static DateTime? PublishedAt(string text)
    {
        var match = Published().Match(text ?? "");
        return
            match.Success
            && DateTime.TryParseExact(
                match.Groups["at"].Value,
                TimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var at
            )
            ? DateTime.SpecifyKind(
                at.AddHours(match.Groups["zone"].Value == "CEST" ? -2 : -1),
                DateTimeKind.Utc
            )
            : null;
    }

    [GeneratedRegex(@"[\s\u00A0]+")]
    private static partial Regex Whitespace();

    // Zero-width marks and soft hyphens an editor leaves inside a word; taken for spaces they would split a ticker.
    [GeneratedRegex(@"[\u00AD\u200B-\u200D\u2060\uFEFF]")]
    private static partial Regex Invisible();

    [GeneratedRegex(@"(?<at>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) (?<zone>CES?T)\b")]
    private static partial Regex Published();
}
