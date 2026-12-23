using Equibles.Core.AutoWiring;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// Makes a filing's text anew from its retained as-filed page with today's converter, and lets it through only when
/// it holds every prose line and figure of the stored text, each figure under the heading it had, and the detector
/// finds nothing lost in it.
/// </summary>
[Service]
public class FilingTextRebuilder
{
    /// <summary>Bump after a change that can let a deferred filing through, so those are tried again.</summary>
    public const int Version = 1;

    private readonly ISecDocumentHtmlNormalizer _normalizer;
    private readonly ISecDocumentHtmlToMarkdownConverter _converter;
    private readonly FilingTableLossDetector _detector;

    public FilingTextRebuilder(
        ISecDocumentHtmlNormalizer normalizer,
        ISecDocumentHtmlToMarkdownConverter converter,
        FilingTableLossDetector detector
    )
    {
        _normalizer = normalizer;
        _converter = converter;
        _detector = detector;
    }

    public FilingTextRebuild Rebuild(string storedText, string originalHtml)
    {
        // The whole page at once, as the import converts a submission, while the detector reads each document by
        // itself: its verdict below is then not a comparison of a conversion with itself.
        var text =
            _converter.Convert(
                _normalizer.NormalizeFragment(FilingOriginalSections.ForText(originalHtml))
            ) ?? string.Empty;
        var original = _detector.Read(originalHtml);
        var stored = new FilingText(storedText);
        var rebuilt = new FilingText(text);
        // Compared again, because the recorded check keeps only its first findings. A filing with a figure out of
        // place is no certain damage, so what else it lost does not make the rebuild safe.
        var moved = FilingTableLossDetector
            .Compare(stored, original)
            .Findings.FirstOrDefault(finding => finding.Kind == FilingTableLossKind.FiguresMoved);
        if (moved != null)
            return Deferred(FilingTextDeferral.FiguresMoved, Describe(moved));

        // A line the new text does hold is the document's own first line, whatever stands after it.
        var held = rebuilt.All.Select(row => row.RowKey).ToHashSet();
        var titles = FilingTextComparison
            .Titles(original, stored)
            .Where(title => !held.Contains(title))
            .ToList();

        if (FilingTextPreservation.LostLine(stored, rebuilt, titles) is { } line)
            return Deferred(FilingTextDeferral.ProseLost, line);
        if (FilingTextPreservation.LostFigures(stored, rebuilt, titles) is { Count: > 0 } figures)
            return Deferred(FilingTextDeferral.FiguresLost, string.Join(" | ", figures));

        if (FilingTextPreservation.MovedFigure(stored, rebuilt) is { } figure)
            return Deferred(FilingTextDeferral.HeadingChanged, figure);

        var report = FilingTableLossDetector.Compare(rebuilt, original);
        return report.Outcome == FilingTableLossOutcome.Clean
            ? new FilingTextRebuild { Text = text }
            : Deferred(
                FilingTextDeferral.NotClean,
                $"{report.Outcome}: {report.Reason ?? Describe(report.Findings.FirstOrDefault())}"
            );
    }

    private static string Describe(FilingTableLossFinding finding) =>
        finding == null
            ? null
            : $"{finding.Kind} {finding.Exhibit} table {finding.Table}, {finding.Row}: {string.Join(" | ", finding.Lost)}";

    private static FilingTextRebuild Deferred(FilingTextDeferral deferral, string detail) =>
        new() { Deferral = deferral, Detail = detail };
}
