using Equibles.Core.AutoWiring;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// Finds the table figures, rows, columns, headings and labels a filing's stored text lost against its retained
/// as-filed page, and what the stored text holds that the page does not. The page is read through today's
/// converter; the stored text may come from any earlier one, so spacing, escapes, joined or split currency cells,
/// footnote marks and lost line breaks are never a difference.
/// </summary>
[Service]
public class FilingTableLossDetector
{
    /// <summary>Bump after a change that can alter an outcome, so recorded filings are compared again.</summary>
    public const int Version = 1;

    private readonly ISecDocumentHtmlNormalizer _normalizer;
    private readonly ISecDocumentHtmlToMarkdownConverter _converter;

    public FilingTableLossDetector(
        ISecDocumentHtmlNormalizer normalizer,
        ISecDocumentHtmlToMarkdownConverter converter
    )
    {
        _normalizer = normalizer;
        _converter = converter;
    }

    public FilingTableLossReport Compare(string storedText, string originalHtml)
    {
        var original = FilingOriginalSections
            .Split(originalHtml)
            .Select(section => new FilingText(
                _converter.Convert(_normalizer.NormalizeFragment(section.Html)),
                section.Exhibit
            ))
            .ToList();
        return new FilingTextComparison(original, new FilingText(storedText)).Report();
    }
}
