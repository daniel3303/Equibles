using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// Splits a retained as-filed page into the submission documents it was stitched from (see
/// <see cref="SecDocumentEnvelopeParser.TryBuildAsFiledHtml"/>), so each is converted by itself: a finding then
/// names its exhibit, and only one document's markup tree is in memory at a time.
/// </summary>
internal static class FilingOriginalSections
{
    private static readonly Regex Opening = new(
        "<section id=\"(?<id>asfiled-\\d+)\" data-asfiled-type=\"(?<type>[^\"]*)\"(?: data-asfiled-file=\"(?<file>[^\"]*)\")?[^>]*>",
        RegexOptions.Compiled
    );

    private static readonly Regex SectionLink = new(
        "href=\"#(?<id>asfiled-\\d+)\"",
        RegexOptions.Compiled
    );

    private static readonly Regex LineBreak = new(
        @"<br\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    /// <summary>
    /// The page made ready to become a text by itself. A link between its documents names the linked file again, as
    /// in the submission: the stitched page's own anchors lead nowhere from a text. A line break gets a space, since
    /// the converter drops the break where it joins cells and "June 30,<br>2026" would read "June 30,2026".
    /// </summary>
    public static string ForText(string html)
    {
        var files = Opening
            .Matches(html)
            .Where(match => match.Groups["file"].Length > 0)
            .ToDictionary(match => match.Groups["id"].Value, match => match.Groups["file"].Value);
        var linked = SectionLink.Replace(
            html,
            match =>
                files.TryGetValue(match.Groups["id"].Value, out var file)
                    ? $"href=\"{file}\""
                    : match.Value
        );
        return LineBreak.Replace(linked, "$0 ");
    }

    public static IEnumerable<(string Exhibit, string Html)> Split(string html)
    {
        var openings = Opening.Matches(html);
        if (openings.Count == 0)
        {
            yield return (null, html);
            yield break;
        }

        // The stitched documents share the stylesheets hoisted into the page's head.
        var head = html[..openings[0].Index];
        for (var i = 0; i < openings.Count; i++)
        {
            var end = i + 1 < openings.Count ? openings[i + 1].Index : html.Length;
            yield return (
                openings[i].Groups["type"].Value,
                string.Concat(head, html.AsSpan(openings[i].Index, end - openings[i].Index))
            );
        }
    }
}
