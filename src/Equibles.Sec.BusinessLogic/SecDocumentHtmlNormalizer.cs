using System.Text;
using AngleSharp.Html.Parser;
using Equibles.Core.AutoWiring;
using Equibles.Sec.BusinessLogic.Normalizers;
using Equibles.Sec.Data.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.BusinessLogic;

[Service(ServiceLifetime.Scoped, typeof(ISecDocumentHtmlNormalizer))]
public class SecDocumentHtmlNormalizer : ISecDocumentHtmlNormalizer
{
    private readonly List<IHtmlNormalizationStep> _steps;

    public SecDocumentHtmlNormalizer()
    {
        _steps =
        [
            new PositionedProseConversionStep(),
            new InlineXbrlProseConversionStep(),
            new XbrlStripStep(),
            new TableNormalizationStep(),
            new PaginationRemovalStep(),
            new HeadingConversionStep(),
            // After headings: the heading step judges a span by its parent, often the link target.
            new NameAnchorRemovalStep(),
            new ListConversionStep(),
            new CurrencyConsolidationStep(),
        ];
    }

    public string Normalize(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var filteredHtml = ExtractAndFilterDocuments(html);
        if (string.IsNullOrEmpty(filteredHtml))
        {
            return string.Empty;
        }

        return RunSteps(filteredHtml);
    }

    public string NormalizeFragment(string html) =>
        string.IsNullOrWhiteSpace(html) ? string.Empty : RunSteps(html);

    private string RunSteps(string html)
    {
        var hiddenCells = new HiddenTableCells(html);
        var parser = new HtmlParser(
            new HtmlParserOptions
            {
                IsAcceptingCustomElementsEverywhere = true,
                OnCreated = hiddenCells.RecordPosition,
                ShouldEmitAttribute = hiddenCells.ObserveAttribute,
            }
        );
        var tempDoc = parser.ParseDocument(html);
        hiddenCells.KeepOriginalCandidates(tempDoc);
        SecAsciiDocument.LiftBlocks(tempDoc);

        StylesheetProseConversionStep.Execute(tempDoc, html);

        foreach (var step in _steps)
        {
            // A hidden span would add columns and put figures under the wrong period in Markdown.
            if (step is TableNormalizationStep)
                hiddenCells.Remove(tempDoc);
            step.Execute(tempDoc);
        }

        return tempDoc.Body?.InnerHtml ?? string.Empty;
    }

    // The TYPE line may carry a descriptive trailer after the bare form name
    // ("10-K   Annual Report") AND the form name itself may contain spaces
    // ("DEF 14A"), so match the longest token prefix that is a registered display
    // name before falling back to the exhibit check on the first token.
    private bool IsAllowedDocumentType(string documentTypeLine)
    {
        var tokens = documentTypeLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var take = tokens.Length; take >= 1; take--)
        {
            if (DocumentType.FromDisplayName(string.Join(' ', tokens[..take])) != null)
            {
                return true;
            }
        }

        var documentType = tokens.Length > 0 ? tokens[0] : documentTypeLine;
        if (documentType.StartsWith("EX-"))
        {
            var exNumberPart = documentType.Substring(3);
            var exNumberPartClean = exNumberPart.Split('.')[0];
            if (int.TryParse(exNumberPartClean, out var exNumber) && exNumber < 100)
            {
                return true;
            }
        }

        return false;
    }

    private string ExtractAndFilterDocuments(string rawText)
    {
        var finalHtml = new StringBuilder();
        var searchText = rawText;
        var startTag = "<DOCUMENT>";
        var endTag = "</DOCUMENT>";

        var pos = 0;
        while (pos < searchText.Length)
        {
            var blockStart = searchText.IndexOf(startTag, pos, StringComparison.OrdinalIgnoreCase);
            if (blockStart == -1)
                break;

            var blockEnd = searchText.IndexOf(
                endTag,
                blockStart,
                StringComparison.OrdinalIgnoreCase
            );
            if (blockEnd == -1)
                break;

            var block = searchText.Substring(blockStart, blockEnd - blockStart + endTag.Length);
            pos = blockEnd + endTag.Length;

            var typeText = SecSgmlEnvelope.TryGetTagLine(block, "TYPE", out var typeLine)
                ? typeLine
                : null;
            if (string.IsNullOrEmpty(typeText) || !IsAllowedDocumentType(typeText))
                continue;

            var filename = ExtractSgmlTagValue(block, "FILENAME");
            if (string.IsNullOrEmpty(filename))
                continue;
            if (
                !filename.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)
                && !filename.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                && !filename.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            )
                continue;

            var content =
                ExtractInnerContent(block, "XBRL") ?? ExtractInnerContent(block, "TEXT") ?? block;
            if (
                filename.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                && SecAsciiDocument.IsPlainText(content)
            )
                content = SecAsciiDocument.ToHtml(content);

            finalHtml.Append(content);
        }

        return finalHtml.ToString();
    }

    private static string ExtractSgmlTagValue(string block, string tagName) =>
        SecSgmlEnvelope.TryGetTagValue(block, tagName, out var value) ? value : null;

    private static string ExtractInnerContent(string block, string tagName)
    {
        var openTag = $"<{tagName}>";
        var closeTag = $"</{tagName}>";

        var openIdx = block.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
        if (openIdx == -1)
            return null;

        var contentStart = openIdx + openTag.Length;
        var closeIdx = block.IndexOf(closeTag, contentStart, StringComparison.OrdinalIgnoreCase);
        if (closeIdx == -1)
            return null;

        return block.Substring(contentStart, closeIdx - contentStart);
    }
}
