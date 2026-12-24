using System.Text;
using Equibles.Core.AutoWiring;
using Markdig;

namespace Equibles.Web.Services;

/// <summary>
/// Reads the bundled CHANGELOG.md, with the changelog folder's entries under its
/// Unreleased heading, and renders it to HTML for the in-app changelog page.
/// Keeps file I/O and Markdown rendering out of the controller.
/// </summary>
[Service]
public class ChangelogService
{
    private const string Unreleased = "## [Unreleased]";

    // Raw HTML is disabled: the CHANGELOG is a trusted repo file, but rendering
    // it with HTML enabled would be a latent stored-XSS sink.
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    /// <summary>
    /// Returns the changelog rendered as HTML, or <c>null</c> when the file
    /// was not shipped with the build (caller falls back to the GitHub copy).
    /// </summary>
    public string RenderHtml()
    {
        var path = Path.Join(AppContext.BaseDirectory, "CHANGELOG.md");
        if (!File.Exists(path))
        {
            return null;
        }

        var markdown = File.ReadAllText(path);
        var unreleased = markdown.IndexOf(Unreleased, StringComparison.Ordinal);
        if (unreleased >= 0)
        {
            var entries = ReadEntries(Path.Join(AppContext.BaseDirectory, "changelog"));
            markdown = markdown.Insert(unreleased + Unreleased.Length, entries);
        }

        return Markdown.ToHtml(markdown, Pipeline);
    }

    /// <summary>
    /// The entries of changes since the last release, one file each, newest first
    /// and joined by section, so ten fixes make one list rather than ten.
    /// </summary>
    private static string ReadEntries(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return "";
        }

        var sections = new SortedDictionary<string, StringBuilder>(StringComparer.Ordinal);
        var entries = Directory
            .GetFiles(folder, "*.md")
            .OrderDescending(StringComparer.Ordinal)
            .Select(File.ReadAllText);
        foreach (var text in entries)
        {
            // An entry that names no section still shows, under Changed.
            var parts = $"\n{text}".Split("\n### ");
            parts[0] = $"Changed\n{parts[0]}";
            foreach (var part in parts)
            {
                var heading = part.IndexOf('\n');
                var entry = heading < 0 ? "" : part[heading..].Trim();
                if (entry.Length == 0)
                {
                    continue;
                }

                var section = part[..heading].Trim();
                sections.TryAdd(section, new StringBuilder());
                sections[section].Append(entry).Append('\n');
            }
        }

        return string.Concat(
            sections.Select(section => $"\n\n### {section.Key}\n\n{section.Value}")
        );
    }
}
