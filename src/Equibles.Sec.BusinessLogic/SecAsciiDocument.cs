using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic;

// An EDGAR ASCII document is plain text whose only markup is the filer manual's layout tags. Parsed
// as HTML its lines run into one paragraph, and an unclosed <CAPTION> takes a table's rows with it,
// which the Markdown conversion then drops with the table; so it is kept as preformatted text.
internal static class SecAsciiDocument
{
    private static readonly Regex LayoutTag = new(
        @"</?(?:PAGE|TABLE|CAPTION|S|C|FN|F\d{1,3}|R)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    // Some filers put HTML in a .txt document; that stays HTML.
    private static readonly Regex HtmlMarkup = new(
        @"<(?:html|body|div|p|font|br|tr|td|span)\b",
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
        return "<pre>\n" + WebUtility.HtmlEncode(lines.ToString().Trim('\n')) + "\n</pre>";
    }
}
