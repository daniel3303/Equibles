using System.Text;
using System.Text.RegularExpressions;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.BusinessLogic.Tokenization;
using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.UnitTests.Sec;

public class TableOpeningNotesTests
{
    // Two statements of one shape, as a quarterly report prints them: only the opening rows differ.
    private static readonly string[] TwoPeriods =
    [
        "Results of operations", // 1
        "",
        "| | Three Months Ended June 30, | |", // 3
        "| --- | --- | --- |",
        "| (in thousands) | 2031 | 2030 |",
        "| Revenue | 100 | 90 |",
        "| Cost of sales | 40 | 35 |",
        "| Gross profit | 60 | 55 |", // 8
        "",
        "| | Nine Months Ended June 30, | |", // 10
        "| --- | --- | --- |",
        "| (in thousands) | 2031 | 2030 |",
        "| Revenue | 300 | 270 |",
        "| Cost of sales | 40 | 35 |",
        "| Gross profit | 260 | 235 |", // 15
    ];

    [Fact]
    public void Above_ChunkStartsInsideTheSecondTable_ShowsThatTablesOpeningRows()
    {
        var note = Note(
            TwoPeriods,
            "| Cost of sales | 40 | 35 |\n| Gross profit | 260 | 235 |",
            14
        );

        note.Should()
            .Be(
                Lines(
                    "_Starts inside the table that begins on line 10. Its opening rows and the nearest headings above this text (one may cover only the rows right below it):_",
                    "    10 │ | | Nine Months Ended June 30, | |",
                    "    12 │ | (in thousands) | 2031 | 2030 |",
                    "     … │ [line 13 left out]"
                )
            );
    }

    [Fact]
    public void Above_StoredStartLineIsOff_FollowsTheRowText()
    {
        var note = Note(TwoPeriods, "| Cost of sales | 40 | 35 |\n| Gross profit | 260 | 235 |", 6);

        note.Should().Contain("begins on line 10.");
    }

    [Fact]
    public void Above_SameRowInBothTables_TakesTheOneNearestTheStartLine()
    {
        Note(TwoPeriods, "| Cost of sales | 40 | 35 |", 7).Should().Contain("begins on line 3.");
        Note(TwoPeriods, "| Cost of sales | 40 | 35 |", 14).Should().Contain("begins on line 10.");
    }

    [Fact]
    public void Above_ChunkCutInsideARow_SaysTheRowsStartIsLeftOut()
    {
        var note = Note(TwoPeriods, "sales | 40 | 35 |\n| Gross profit | 260 | 235 |", 14);

        note.Should().EndWith(Lines("[lines 13–14 left out, up to where the text below starts]"));
    }

    [Fact]
    public void Above_ChunkCutInsideAnOpeningRow_ShowsThatRowWhole()
    {
        var note = Note(TwoPeriods, "2031 | 2030 |\n| Revenue | 300 | 270 |", 12);

        note.Should()
            .Contain("| | Nine Months Ended June 30, | |")
            .And.Contain("| (in thousands) | 2031 | 2030 |");
    }

    [Fact]
    public void Above_ChunkWithoutLineBreaks_IsFoundAllTheSame()
    {
        var note = Note(TwoPeriods, "sales | 40 | 35 | | Gross profit | 260 | 235 |", 14);

        note.Should().Contain("begins on line 10.");
    }

    [Fact]
    public void Above_ExcerptCutsTheHeaderOutOfItsChunk_ShowsTheHeader()
    {
        var passage = string.Join('\n', TwoPeriods[9..]);
        var excerpt = PassageExcerpt.Around(passage, "gross profit", 35);
        excerpt.Text.Should().StartWith("| Gross profit | 260");

        var note = new TableOpeningNotes(TwoPeriods).Above(
            new Chunk { Content = passage, StartLineNumber = 10 },
            excerpt
        );

        note.Should()
            .Contain("| | Nine Months Ended June 30, | |")
            .And.Contain("[lines 13–14 left out]");
    }

    [Theory]
    [InlineData("| Cost of sales | 40 | 36 |\n| Gross profit | 260 | 235 |")]
    [InlineData("Results of operations")]
    [InlineData("| | Nine Months Ended June 30, | |\n| --- | --- | --- |")]
    public void Above_NoExactMatchOrNotInsideATable_AddsNothing(string content)
    {
        Note(TwoPeriods, content, 10).Should().BeNull();
    }

    [Fact]
    public void Above_SecondExcerptOfOneTable_DoesNotRepeatTheRows()
    {
        var notes = new TableOpeningNotes(TwoPeriods);

        notes.Above(14).Should().Contain("Nine Months Ended");
        notes
            .Above(15)
            .Should()
            .Be(
                Lines(
                    "_Starts inside the table that begins on line 10. Its opening rows are printed above._"
                )
            );
    }

    [Fact]
    public void Above_OneTableStacksTwoPeriods_ShowsTheNearerPeriodAndLabel()
    {
        string[] lines =
        [
            "| | Three Months Ended June 30, | |",
            "| --- | --- | --- |",
            "| | 2031 | 2030 |",
            "| Revenue | 100 | 90 |",
            "| Nine Months Ended June 30, | | |", // 5
            "| | 2031 | 2030 |",
            "| Revenue | 300 | 270 |",
            "| Operating expenses: | | |", // 8
            "| Research | 20 | 10 |",
            "| Selling | 30 | 25 |",
        ];

        var note = new TableOpeningNotes(lines).Above(10);

        note.Should()
            .Contain("     5 │ | Nine Months Ended June 30, | | |")
            .And.Contain("     6 │ | | 2031 | 2030 |")
            .And.Contain("     8 │ | Operating expenses: | | |");
    }

    [Fact]
    public void Above_SecondExcerptUnderANewHeading_ShowsOnlyThatHeading()
    {
        string[] lines =
        [
            "| | 2031 | 2030 |",
            "| --- | --- | --- |",
            "| Revenue | 100 | 90 |",
            "| Costs | 60 | 55 |",
            "| Operating expenses: | | |",
            "| Research | 20 | 10 |",
        ];
        var notes = new TableOpeningNotes(lines);
        notes.Above(4);

        notes
            .Above(6)
            .Should()
            .Contain("Its opening rows are printed above; the nearest headings")
            .And.Contain("     5 │ | Operating expenses: | | |")
            .And.NotContain("2031");
    }

    [Fact]
    public void Above_ColumnRowSetAgainForASecondSection_ShowsThatSection()
    {
        string[] lines =
        [
            "| Description | Contracts | Value |",
            "| --- | --- | --- |",
            "| Call A | 10 | 100 |",
            "| (0.4%) | PUT OPTIONS | |",
            "| Description | Contracts | Value |",
            "| Put A | 20 | 200 |",
            "| Put B | 30 | 300 |",
        ];

        new TableOpeningNotes(lines)
            .Above(7)
            .Should()
            .Contain("     4 │ | (0.4%) | PUT OPTIONS | |");
    }

    [Fact]
    public void Above_TablesWithNoBlankLineBetween_KeepsThemApart()
    {
        string[] lines =
        [
            "| Three months | 2031 |",
            "| --- | --- |",
            "| Revenue | 100 |",
            "| Nine months | 2031 |",
            "| --- | --- |",
            "| Revenue | 300 |",
            "| Costs | 200 |",
        ];

        new TableOpeningNotes(lines)
            .Above(7)
            .Should()
            .Contain("begins on line 4.")
            .And.NotContain("Three months");
    }

    [Theory]
    [InlineData("| Revenue | 100 |")]
    [InlineData("| (in thousands) | |")]
    public void Above_NoRowNamesTheColumns_SaysTheHeaderIsUncertain(string firstRow)
    {
        string[] lines = [firstRow, "| --- | --- |", "| Costs | 60 |", "| Profit | 40 |"];

        new TableOpeningNotes(lines)
            .Above(4)
            .Should()
            .Contain("Header uncertain")
            .And.Contain("read from line 1 with ReadDocumentLines");
    }

    [Fact]
    public void Above_OpeningRowsPassTheCap_PrintsWholeRowsAndSaysUncertain()
    {
        var wide = $"| {new string('a', 500)} | b |";
        string[] lines =
        [
            "| Topic | Answer |",
            "| --- | --- |",
            wide,
            wide,
            "| Last | c |",
            "| End | d |",
        ];

        var note = new TableOpeningNotes(lines).Above(6);

        note.Should().Contain("Header uncertain").And.Contain("[lines 4–5 left out]");
        Regex.Matches(note, "a{500}").Should().ContainSingle();
    }

    // Chunks are cleaned copies of the stored text, so this runs the real chunker over raw Markdown
    // with the markup and entities filings keep.
    [Fact]
    public void Above_ChunksOfALongTableWithMarkup_AllFindTheTable()
    {
        var text = new StringBuilder("Opening paragraph.\n\n\n\n");
        text.Append("| Holding<br>name | Shares &amp; units | Value |\n| --- | --- | --- |\n");
        for (var i = 0; i < 400; i++)
        {
            text.Append($"| Smith &amp; Sons<br>No. {i} &lt;5% | {i + 100} | {i},{i + 100} |\n");
        }
        var chunks = new ChunkingStrategy(new TokenCounter()).SplitIntoChunks(text.ToString());
        chunks.Count.Should().BeGreaterThan(5);

        chunks
            .Skip(1)
            .Select(chunk =>
                Note(text.ToString().Split('\n'), chunk.Content, chunk.StartLineNumber)
            )
            .Should()
            .AllSatisfy(note =>
                note.Should()
                    .Contain("     5 │ | Holding<br>name | Shares &amp; units | Value |")
                    .And.NotContain("uncertain")
            );
    }

    [Fact]
    public void Above_ChunkCutInsideATag_IsFoundByItsCells()
    {
        string[] lines =
        [
            "Intro <b>note</b>",
            "| Holding | Shares | Value |",
            "| --- | --- | --- |",
            "| Smith<br>Class A | 1,000,000 | 2,000,000 |",
            "| Jones<br>Class A | 3,000,000 | 4,000,000 |",
        ];
        const string cells =
            "Class A | 1,000,000 | 2,000,000 |\n| Jones Class A | 3,000,000 | 4,000,000 |";

        Note(lines, "br>" + cells, 4).Should().Contain("     2 │ | Holding | Shares | Value |");
        Note(lines, "/b> | Holding | Shares | Value | | Smith " + cells, 1).Should().BeNull();
    }

    [Fact]
    public void Above_OpeningRowsStandInAnotherFundsPart_LeavesThemOutAndSaysSo()
    {
        string[] lines =
        [
            "Schedules", // 1
            "| Growth Fund | Shares | Value |",
            "| --- | --- | --- |",
            "| Alpha | 10 | 20 |",
            "| Value Fund | | |", // 5
            "| Beta | 30 | 40 |",
            "| Gamma | 50 | 60 |",
        ];
        var boundary = string.Join('\n', lines[..4]).Length + 1;
        var notes = new TableOpeningNotes(lines);

        var own = notes.Above(7, otherParts: [(10, boundary)]);
        var open = notes.Above(7);

        own.Should()
            .Contain("| Value Fund | | |")
            .And.Contain("belong to another fund's part are left out")
            .And.Contain("from line 2.")
            .And.NotContain("Growth Fund")
            .And.NotContain("Alpha");
        open.Should().Contain("| Growth Fund | Shares | Value |").And.NotContain("another fund");
    }

    private static string Note(string[] lines, string content, int startLine) =>
        new TableOpeningNotes(lines).Above(
            new Chunk { Content = content, StartLineNumber = startLine },
            PassageExcerpt.Around(content, null, 0)
        );

    private static string Lines(params string[] lines) =>
        string.Concat(lines.Select(line => line + Environment.NewLine));
}
