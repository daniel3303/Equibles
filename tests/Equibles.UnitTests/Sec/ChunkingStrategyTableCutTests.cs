using System.Net;
using System.Text.RegularExpressions;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.BusinessLogic.Tokenization;

namespace Equibles.UnitTests.Sec;

public class ChunkingStrategyTableCutTests
{
    // The tokens of one window; a piece may hold a few more where a cut falls inside a token.
    private const int WindowTokens = 1024;

    private static readonly TokenCounter Tokens = new();
    private readonly ChunkingStrategy _strategy = new(Tokens);

    // A filed annual report's list of exhibits, in the markup its tables are stored with: one line a
    // table. The window ends inside a row, which used to leave "td>001-3642110.502/24/21".
    [Fact]
    public void SplitIntoChunks_FiledExhibitIndex_KeepsEveryExhibitWithItsFilingDate()
    {
        var text = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Sec",
                "annual-report-exhibit-index.txt"
            )
        );

        var chunks = Split(text);

        chunks.Should().HaveCountGreaterThan(1);
        chunks.Should().OnlyContain(chunk => !chunk.Content.Contains("td>"));
        foreach (Match row in Regex.Matches(text, "<tr>(.*?)</tr>"))
        {
            var cells = Regex
                .Matches(row.Value, "<td[^>]*>([^<]+)</td>")
                .Select(cell => WebUtility.HtmlDecode(cell.Groups[1].Value));
            chunks.Should().Contain(chunk => chunk.Content.Contains(string.Join(' ', cells)));
        }
    }

    [Fact]
    public void SplitIntoChunks_LongMarkdownTable_StartsAndEndsEveryPieceAtARow()
    {
        var rows = Enumerable
            .Range(1, 400)
            .Select(row => $"| Item {row} | {row * 1.5:0.0} | {row * 7.25:0.00} |")
            .ToList();
        var text =
            "Results of operations.\n\n| Item | 2031 | 2030 |\n| --- | --- | --- |\n"
            + string.Join('\n', rows)
            + "\n\nThe table above is unaudited.";

        var chunks = Split(text);

        chunks.Should().HaveCountGreaterThan(3);
        chunks.Skip(1).Should().OnlyContain(chunk => text[chunk.StartPosition - 1] == '\n');
        chunks.SkipLast(1).Should().OnlyContain(chunk => text[chunk.EndPosition - 1] == '\n');
        foreach (var row in rows)
            chunks.Should().Contain(chunk => chunk.Content.Contains(row));
        // Neighbours still repeat whole rows.
        chunks[1].StartPosition.Should().BeLessThan(chunks[0].EndPosition);
    }

    [Fact]
    public void SplitIntoChunks_HtmlTableOnOneLine_NeverCutsARowOrGluesItsCells()
    {
        var text =
            "Exhibits.\n\n<table><tbody>"
            + string.Concat(
                Enumerable
                    .Range(1, 300)
                    .Select(row => $"<tr><td>10.{row}</td><td>Form of Agreement {row}</td></tr>")
            )
            + "</tbody></table>\n\nSignatures follow.";

        var chunks = Split(text);

        chunks.Should().HaveCountGreaterThan(3);
        for (var row = 1; row <= 300; row++)
            chunks
                .Should()
                .Contain(chunk =>
                    Regex.IsMatch(chunk.Content, $@"10\.{row} Form of Agreement {row}\b")
                );
        chunks.Should().OnlyContain(chunk => !chunk.Content.Contains('>'));
        chunks
            .Skip(1)
            .SkipLast(1)
            .Should()
            .OnlyContain(chunk => text.Substring(chunk.StartPosition, 3) == "<tr");
    }

    [Fact]
    public void SplitIntoChunks_HtmlRowLongerThanAWindow_CutsBetweenItsCells()
    {
        var cells = Enumerable.Range(1, 500).Select(cell => $"Figure {cell} is {cell}.5").ToList();
        var text =
            "<table><tr><td>Head</td></tr><tr>"
            + string.Concat(cells.Select(cell => $"<td>{cell}</td>"))
            + "</tr><tr><td>Tail</td></tr></table>";

        var chunks = Split(text);

        chunks.Should().HaveCountGreaterThan(3);
        foreach (var cell in cells)
            chunks.Should().Contain(chunk => $"{chunk.Content} ".Contains($"{cell} "));
        chunks.Should().OnlyContain(chunk => !chunk.Content.Contains('>'));
    }

    [Fact]
    public void SplitIntoChunks_MarkdownRowLongerThanAWindow_CutsBetweenItsCells()
    {
        var cells = Enumerable.Range(1, 500).Select(cell => $"Figure {cell} is {cell}.5").ToList();
        var text = $"| Head |\n| {string.Join(" | ", cells)} |\n| Tail |";

        var chunks = Split(text);

        chunks.Should().HaveCountGreaterThan(3);
        foreach (var cell in cells)
            chunks.Should().Contain(chunk => $"{chunk.Content} |".Contains($"| {cell} |"));
    }

    [Fact]
    public void SplitIntoChunks_CellLongerThanAWindow_CutsAtASpaceOutsideTags()
    {
        var words = Enumerable.Range(1, 1500).Select(word => $"{word}.75").ToList();
        var text =
            "<table><tr><td>Note</td><td>"
            + string.Join(" <strong class=\"a b\">and</strong> ", words)
            + "</td></tr></table>";

        var chunks = Split(text);

        chunks.Should().HaveCountGreaterThan(3);
        foreach (var word in words)
            chunks.Should().Contain(chunk => $" {chunk.Content} ".Contains($" {word} "));
        chunks.Should().OnlyContain(chunk => !chunk.Content.Contains("class"));
        chunks.Should().OnlyContain(chunk => !chunk.Content.Contains('>'));
    }

    [Fact]
    public void SplitIntoChunks_DataTableInsideALayoutCell_KeepsTheInnerRowsWhole()
    {
        var text =
            "<table><tr><td>Statements<table>"
            + string.Concat(
                Enumerable
                    .Range(1, 300)
                    .Select(row => $"<tr><td>Line {row}</td><td>{row}.25</td></tr>")
            )
            + "</table></td><td>Side note</td></tr></table>";

        var chunks = Split(text);

        chunks.Should().HaveCountGreaterThan(2);
        for (var row = 1; row <= 300; row++)
            chunks.Should().Contain(chunk => $"{chunk.Content} ".Contains($"Line {row} {row}.25 "));
        chunks[^1].Content.Should().EndWith("300.25 Side note");
    }

    [Fact]
    public void SplitIntoChunks_TableNeverClosed_StillCoversTheWholeText()
    {
        var text =
            "<table><tr><td>Open</td></tr>"
            + string.Concat(Enumerable.Repeat("The company did not close its table. ", 400));

        Split(text).Should().HaveCountGreaterThan(2);
    }

    [Theory]
    [InlineData("<table><tr><td>Open</td></tr>")]
    [InlineData("<table><tr><td>Open<table><tr><td>Closed</td></tr></table></td></tr>")]
    [InlineData("<table\n class=\"wide\"><tr><td>Open</td></tr>")]
    [InlineData("<table><tr><td\n class=\"wide\">Open</td></tr>")]
    public void SplitIntoChunks_TablesAfterOneNeverClosed_KeepTheirRowsWhole(string neverClosed)
    {
        var text =
            $"{neverClosed}\n| Item | 2031 |\n| --- | --- |\n"
            + string.Concat(
                Enumerable.Range(1, 300).Select(row => $"| Line {row} of the plan | {row}.25 |\n")
            )
            + "\n<table>"
            + string.Concat(
                Enumerable
                    .Range(1, 300)
                    .Select(row => $"<tr><td>Note {row}</td><td>{row}.75</td></tr>")
            )
            + "</table>\n\nSignatures follow.";

        var chunks = Split(text);

        for (var row = 1; row <= 300; row++)
        {
            chunks
                .Should()
                .Contain(chunk => chunk.Content.Contains($"| Line {row} of the plan | {row}.25 |"));
            chunks
                .Should()
                .Contain(chunk => Regex.IsMatch(chunk.Content, $@"\bNote {row} {row}\.75\b"));
        }
        chunks
            .Skip(1)
            .Should()
            .OnlyContain(chunk =>
                text[chunk.StartPosition - 1] == '\n'
                || text.Substring(chunk.StartPosition, 3) == "<tr"
            );
    }

    // This much prose puts the start of the overlap at the opening tag, whose own line break is where
    // the table would end: the second passage then started with the rest of the tag.
    [Theory]
    [InlineData("<table\n class=\"wide\">")]
    [InlineData("<table><tr><td\n class=\"wide\">")]
    public void SplitIntoChunks_TagOverALineBreakInATableNeverClosed_IsNotCut(string opening)
    {
        for (var words = 880; words < 900; words++)
        {
            var text =
                string.Concat(Enumerable.Repeat(" word", words))
                + $"\n{opening}Open\n"
                + string.Concat(Enumerable.Repeat("The table was not closed. ", 300));

            Split(text).Should().OnlyContain(chunk => !chunk.Content.Contains("wide"));
        }
    }

    // What holds for every text: no stretch is lost, each piece is later than the one before it and
    // no longer than a window, and its line is where it starts.
    private List<ChunkInfo> Split(string text)
    {
        var chunks = _strategy.SplitIntoChunks(text);

        chunks[0].StartPosition.Should().Be(0);
        chunks[^1].EndPosition.Should().Be(text.Length);
        for (var i = 0; i < chunks.Count; i++)
        {
            var (start, end, line, _) = chunks[i];
            if (i > 0)
            {
                start.Should().BeGreaterThan(chunks[i - 1].StartPosition);
                start.Should().BeLessThanOrEqualTo(chunks[i - 1].EndPosition);
            }
            Tokens.CountTokens(text[start..end]).Should().BeLessThanOrEqualTo(WindowTokens + 4);
            line.Should().Be(text.AsSpan(0, start).Count('\n') + 1);
        }
        return chunks;
    }
}
