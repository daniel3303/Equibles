using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// The part of a passage to print for a query, for callers that format their own answer.
/// </summary>
/// <param name="Text">The excerpt, without any mark where it was cut.</param>
/// <param name="LinesAbove">
/// How many lines of the passage stand above the excerpt: add it to the passage's own start line
/// for the line the excerpt begins on.
/// </param>
/// <param name="CutAbove">Whether passage text was left out before the excerpt.</param>
/// <param name="CutBelow">Whether passage text was left out after the excerpt.</param>
public sealed record PassageExcerpt(string Text, int LinesAbove, bool CutAbove, bool CutBelow)
{
    // Markdown image references in chunk content (slide-deck captures embed one per slide)
    // add tokens without information for a text consumer — the file name is meaningless
    // outside the original filing. Stripped at render time only; the stored chunk content
    // is untouched.
    private static readonly Regex ImageMarkdown = new(
        @"!\[[^\]]*\]\([^)]*\)",
        RegexOptions.Compiled
    );

    /// <summary>The passage text that stands above the excerpt, empty when it starts the passage.</summary>
    public string TextAbove { get; init; } = string.Empty;

    /// <summary>
    /// Cuts <paramref name="passage"/> to <paramref name="maxChars"/> around the words that match
    /// <paramref name="query"/>, or from its start when no query is given or none of its words is
    /// there. Zero or less keeps the whole passage.
    /// </summary>
    public static PassageExcerpt Around(string passage, string query, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(passage))
        {
            return new PassageExcerpt(passage, 0, false, false);
        }

        var stripped = ImageMarkdown.Replace(passage, string.Empty);
        var text = stripped.Trim();
        if (maxChars <= 0 || text.Length <= maxChars)
        {
            return new PassageExcerpt(text, 0, false, false);
        }

        var window = ExcerptWindow.Find(text, query, maxChars);
        var linesAbove = 0;
        if (window.Start > 0)
        {
            var trimmed = stripped.Length - stripped.TrimStart().Length;
            linesAbove = stripped[..(trimmed + window.Start)].Count(c => c == '\n');
        }

        return new PassageExcerpt(
            text[window.Start..window.End].TrimEnd(),
            linesAbove,
            CutAbove: window.Start > 0,
            CutBelow: window.End < text.Length
        )
        {
            TextAbove = text[..window.Start],
        };
    }
}
