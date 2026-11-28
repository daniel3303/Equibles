using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;

namespace Equibles.Sec.BusinessLogic;

// An EDGAR ASCII document is plain text whose only markup is the filer manual's layout tags. Parsed
// as HTML its lines run into one paragraph, and an unclosed <CAPTION> takes a table's rows with it,
// which the Markdown conversion then drops with the table; so it is kept as preformatted text.
internal static class SecAsciiDocument
{
    private const string BlockAttribute = "data-sec-ascii";

    private static readonly Regex LayoutTag = new(
        @"</?(?:PAGE|TABLE|CAPTION|S|C|FN|F\d{1,3}|R)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    // Some filers put HTML in a .txt document; that stays HTML. The layout tags (TABLE, CAPTION, S)
    // are left out, since an ASCII document uses them too.
    private static readonly Regex HtmlMarkup = new(
        @"<(?:html|head|body|title|div|p|pre|font|br|hr|center|span|b|i|u|em|strong|small|big|sup|sub|tt|code|img|ul|ol|li|dl|dt|dd|blockquote|h[1-6]|tr|td|th|thead|tbody)\b|<a\s",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    public static bool IsPlainText(string text) => !HtmlMarkup.IsMatch(text);

    public static string ToHtml(string text)
    {
        var lines = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            // Blanked to their own width, so the columns of the row they sit in stay aligned.
            var blanked = LayoutTag.Replace(line.TrimEnd('\r'), tag => new string(' ', tag.Length));
            if (string.IsNullOrWhiteSpace(blanked) && !string.IsNullOrWhiteSpace(line))
                continue;
            lines.Append(blanked.TrimEnd()).Append('\n');
        }

        // The parser drops one newline right after <pre>, so the first line keeps its indent.
        return $"<pre {BlockAttribute}>\n"
            + WebUtility.HtmlEncode(lines.ToString().Trim('\n'))
            + "\n</pre>";
    }

    // An earlier document can leave a tag open (<b>, <a href>, <span>), and the parser then puts the
    // block inside it, where the Markdown conversion drops it: it keeps no block in inline content.
    // Each block is lifted to the body, splitting the elements around it so later text keeps its order.
    public static void LiftBlocks(IHtmlDocument doc)
    {
        foreach (var block in doc.QuerySelectorAll($"pre[{BlockAttribute}]").ToList())
        {
            while (block.ParentElement is { } parent and not IHtmlBodyElement)
            {
                var tail = (IElement)parent.Clone(deep: false);
                while (block.NextSibling is { } next)
                    tail.AppendChild(next);
                parent.After(block);
                if (tail.HasChildNodes)
                    block.After(tail);
            }

            block.RemoveAttribute(BlockAttribute);
        }
    }
}
