using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Equibles.Integrations.NasdaqNordic.Notices;

// Reads the two documents the publisher serves. A document without the parts that make it a feed or a notice is refused
// whole, so an error page is asked for again instead of being kept as a notice that states nothing.
public static partial class NasdaqNordicNoticeParser
{
    private const string MarketDomain = "/rss/market";
    private const string PublisherDomain = "/rss/company";
    private const string CategoryDomain = "/rss/category";

    // An item that names no notice is counted, not refused: refusing the feed over it would lose the items beside it.
    public static NasdaqNordicNoticeFeedReply ReadFeed(string xml)
    {
        var read = Load(xml).Root?.Element("channel")?.Elements("item").Select(Item).ToList() ?? [];
        var items = read.Where(item => item != null).ToList();
        if (items.Count == 0)
            throw new InvalidDataException("Nasdaq notice feed has changed shape.");
        return new NasdaqNordicNoticeFeedReply(items, read.Count - items.Count);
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

    private static XDocument Load(string xml)
    {
        try
        {
            using var text = new StringReader(xml ?? "");
            using var reader = XmlReader.Create(
                text,
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }
            );
            return XDocument.Load(reader);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException("Nasdaq notice feed is not XML.", exception);
        }
    }

    private static NasdaqNordicNoticeItem Item(XElement item)
    {
        var address = NasdaqNordicNoticeAddress.TryParse(item.Element("link")?.Value);
        if (
            address == null
            || !DateTimeOffset.TryParseExact(
                item.Element("pubDate")?.Value.Trim(),
                "r",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var publishedAt
            )
        )
            return null;
        return new NasdaqNordicNoticeItem
        {
            Address = address,
            Title = Line(item.Element("title")?.Value),
            Market = Category(item, MarketDomain),
            Publisher = Category(item, PublisherDomain),
            Category = Category(item, CategoryDomain),
            PublishedAt = publishedAt.UtcDateTime,
        };
    }

    private static string Category(XElement item, string domain) =>
        Line(
            item.Elements("category")
                .FirstOrDefault(category =>
                    category.Attribute("domain")?.Value.EndsWith(domain, StringComparison.Ordinal)
                    == true
                )
                ?.Value
        );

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

    // The page states its own clock, always Central European ("2026-12-22 10:44:18 CET").
    private static DateTime? PublishedAt(string text)
    {
        var match = Published().Match(text ?? "");
        return
            match.Success
            && DateTime.TryParseExact(
                match.Groups["at"].Value,
                "yyyy-MM-dd HH:mm:ss",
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
