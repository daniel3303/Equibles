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
        "<section id=\"asfiled-\\d+\" data-asfiled-type=\"(?<type>[^\"]*)\"[^>]*>",
        RegexOptions.Compiled
    );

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
