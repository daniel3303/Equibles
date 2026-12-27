using System.Text.RegularExpressions;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.BusinessLogic.Tokenization;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Whether stored passages say what their text says decides if a replay replaces them, so each way
/// they were damaged is told from a mere difference in the cuts.
/// </summary>
public class ChunkingStrategyComparisonTests
{
    private static readonly string Text = File.ReadAllText(
        Path.Combine(
            AppContext.BaseDirectory,
            "TestAssets",
            "Sec",
            "annual-report-exhibit-index.txt"
        )
    );
    private static readonly int Row = Text.IndexOf("<tr><td>10.1+", StringComparison.Ordinal);

    private readonly ChunkingStrategy _strategy = new(new TokenCounter());

    [Fact]
    public void HoldTheirText_PassagesCutElsewhere_AreTrueToTheText()
    {
        // The second passage starts at a row and was cleaned with its table opened again.
        var second = _strategy.CleanText("<table><tr><td>" + Text[Row..]);

        _strategy.HoldTheirText(Text, [First(Row), Second(Row, second)]).Should().BeTrue();
    }

    [Fact]
    public void HoldTheirText_CellsRunTogether_AreDamaged()
    {
        // The parser drops the cell tags of a stretch that lacks its table's opening tag.
        var glued = _strategy.CleanText(Text[Row..]);

        glued.Should().Contain("10-K001-3642110.102/24/21");
        _strategy.HoldTheirText(Text, [First(Row), Second(Row, glued)]).Should().BeFalse();
    }

    [Fact]
    public void HoldTheirText_PassageThatStartsInsideATag_IsDamaged()
    {
        var start = Row + 5;
        var content = _strategy.CleanText("<table><tr><td>" + Text[start..]);

        content.Should().StartWith("td>10.1+");
        _strategy.HoldTheirText(Text, [First(start), Second(start, content)]).Should().BeFalse();
    }

    [Fact]
    public void HoldTheirText_LineBreaksLost_AreDamaged()
    {
        var first = First(Row);

        _strategy
            .HoldTheirText(
                Text,
                [
                    first with
                    {
                        Content = Regex.Replace(first.Content, @"\s+", " "),
                    },
                    Second(Row, _strategy.CleanText("<table><tr><td>" + Text[Row..])),
                ]
            )
            .Should()
            .BeFalse();
    }

    // The escaped brackets of a converted table stay as they are; the lost line breaks tell.
    [Fact]
    public void HoldTheirText_FlattenedTableWithEscapedBrackets_IsDamaged()
    {
        const string text =
            "| \\(In thousands\\) | 2025 | 2024 |\n"
            + "| --- | --- | --- |\n"
            + "| Net loss | \\(1,204\\) | \\(987\\) |\n";
        var whole = new ChunkInfo(0, text.Length, 1, _strategy.CleanText(text));

        whole.Content.Should().Contain("\\(In thousands\\)");
        _strategy.HoldTheirText(text, [whole]).Should().BeTrue();
        _strategy
            .HoldTheirText(
                text,
                [whole with { Content = Regex.Replace(whole.Content, @"\s+", " ") }]
            )
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(-1, 40, 1)]
    [InlineData(0, 40, 2)]
    [InlineData(0, 40, 1)]
    public void HoldTheirText_WrongPositionsOrLinesOrAMissingStretch_AreDamaged(
        int start,
        int end,
        int line
    )
    {
        var text = "Revenue rose in the year. Costs fell in every segment.\nNothing else changed.";

        _strategy
            .HoldTheirText(text, [new ChunkInfo(start, end, line, text[..40])])
            .Should()
            .BeFalse();
        _strategy.HoldTheirText(text, [new ChunkInfo(0, text.Length, 1, text)]).Should().BeTrue();
    }

    [Fact]
    public void FindFault_PassagesOfTheChunker_HaveNone() =>
        _strategy.FindFault(Text, _strategy.SplitIntoChunks(Text)).Should().BeNull();

    [Fact]
    public void FindFault_GapOrNoProgressOrTooLong_IsNamed()
    {
        ChunkInfo Passage(int start, int end) => new(start, end, 1, "any");

        _strategy.FindFault(Text, []).Should().NotBeNull();
        _strategy
            .FindFault(Text, [Passage(0, 100), Passage(101, Text.Length)])
            .Should()
            .Contain("100 to 101");
        _strategy
            .FindFault(Text, [Passage(0, 1000), Passage(0, Text.Length)])
            .Should()
            .Contain("starts at 0");
        _strategy.FindFault(Text, [Passage(0, 1000)]).Should().Contain("from 1000 on");
        _strategy.FindFault(Text, [Passage(0, Text.Length)]).Should().Contain("tokens long");
    }

    private ChunkInfo First(int end) => new(0, end, 1, _strategy.CleanText(Text[..end]));

    private static ChunkInfo Second(int start, string content) =>
        new(start, Text.Length, Text.AsSpan(0, start).Count('\n') + 1, content);
}
