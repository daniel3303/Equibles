using Equibles.Sec.BusinessLogic;
using Equibles.Sec.BusinessLogic.TableLoss;
using Equibles.Sec.Data.Models;

namespace Equibles.UnitTests.Sec.TableLoss;

/// <summary>Replays the recorded filings of <see cref="FilingTableLossDetectorTests"/> through a rebuild.</summary>
public class FilingTextRebuilderTests
{
    private const string Release = """
        <section id="asfiled-0" data-asfiled-type="8-K" data-asfiled-file="a-8k.htm">
        <p>The release is furnished as <a href="#asfiled-1">Exhibit 99.1</a> to this report.</p>
        </section>
        <section id="asfiled-1" data-asfiled-type="EX-99.1" data-asfiled-file="a-ex991.htm">
        <p>Revenue grew 14 percent on strong demand in every region.</p>
        <p>Stores opened this year: 14</p>
        <table>
          <tr><td></td><td>June 30, 2026</td><td>December 31, 2025</td></tr>
          <tr><td>Cash</td><td>1,250</td><td>1,100</td></tr>
          <tr><td>Goodwill</td><td>28,772</td><td>28,772</td></tr>
        </table>
        </section>
        """;

    private static readonly SecDocumentHtmlNormalizer Normalizer = new();
    private static readonly SecDocumentHtmlToMarkdownConverter Converter = new();
    private static readonly string Damaged = Converted(Release).Replace("| 1,250 |", "|  |");

    [Theory]
    [InlineData("fifth-third", "Cash and due from banks", "3,009")]
    [InlineData("diamondback", "Lease operating expenses", "5.90")]
    [InlineData("legence", "Consolidated Revenues", "737,642")]
    [InlineData("itt", "Goodwill", "3,787.9")]
    [InlineData("organogenesis", "Net product revenue", "29,455")]
    [InlineData("slr-investment", "Net Portfolio", "44.7")]
    [InlineData("msg-entertainment", "Operating Income", "11.2")]
    [InlineData("darden", "Olive Garden", "297.3")]
    [InlineData("icf", "", "2025")]
    [InlineData("montauk", "", "2025")]
    public void Rebuild_RecordedDamagedFiling_HoldsWhatWasLost(
        string name,
        string row,
        string figure
    )
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", "TableLoss", name);
        var page = File.ReadAllText(path + ".html");

        var rebuild = Build().Rebuild(File.ReadAllText(path + ".md"), page);

        rebuild.Deferral.Should().BeNull(rebuild.Detail);
        rebuild
            .Text.Split('\n')
            .Should()
            .Contain(line => line.StartsWith('|') && line.Contains(row) && line.Contains(figure));
    }

    // The page links its documents by its own anchors, which lead nowhere from a text.
    [Fact]
    public void Rebuild_LinkToAnExhibit_NamesItsFile()
    {
        Build()
            .Rebuild(Damaged, Release)
            .Text.Should()
            .Contain("[Exhibit 99.1](a-ex991.htm)")
            .And.Contain("| Cash | 1,250 | 1,100 |");
    }

    // The converter joins these cells and drops the break inside one.
    [Fact]
    public void Rebuild_LineBreakInsideAJoinedCell_KeepsTheWordsApart()
    {
        const string page =
            "<table><tr><td></td><td colspan=\"2\">June 30,<br>2026</td><td colspan=\"2\">June 30,<br>2025</td></tr>"
            + "<tr><td>Cash</td><td>$</td><td>1,250</td><td>$</td><td>1,100</td></tr></table>";

        Build()
            .Rebuild("| | June 30, 2026 | June 30, 2025 |\n| Cash | | 1,100 |", page)
            .Text.Should()
            .Contain("| June 30, 2026 | June 30, 2025 |");
    }

    [Theory]
    // An exhibit the page does not hold.
    [InlineData("\n\nEX-99.2\n\nThe dividend is payable to holders of record.\n", "EX-99.2")]
    // A line stored twice and filed once.
    [InlineData(
        "\n\nRevenue grew 14 percent on strong demand in every region.\n",
        "Revenue grew 14 percent on strong demand in every region."
    )]
    public void Rebuild_ProseThePageLacks_IsDeferred(string added, string line)
    {
        var rebuild = Build().Rebuild(Damaged + added, Release);

        rebuild.Deferral.Should().Be(FilingTextDeferral.ProseLost);
        rebuild.Detail.Should().Be(line);
        rebuild.Text.Should().BeNull();
    }

    [Fact]
    public void Rebuild_TitleOfAnOlderConverter_IsNoProse()
    {
        var stored = Damaged.Replace("Revenue grew", "EX-99.1\n\nRevenue grew");

        Build().Rebuild(stored, Release).Deferral.Should().BeNull();
    }

    [Fact]
    public void Rebuild_FigureThePageLacks_IsDeferred()
    {
        var stored = Damaged.Replace("| Goodwill |", "| Backlog | 6,543 | 6,001 |\n| Goodwill |");

        var rebuild = Build().Rebuild(stored, Release);

        rebuild.Deferral.Should().Be(FilingTextDeferral.FiguresLost);
        rebuild.Detail.Should().Be("6543 | 6001");
    }

    // A converter that reads the whole page worse than each of its documents. The text it makes is the stored one, so
    // this also keeps an identical text from being written again.
    [Fact]
    public void Rebuild_TextThatLostTheSameFigure_IsDeferred()
    {
        var rebuild = Build(new WholePageConverter()).Rebuild(Damaged, Release);

        rebuild.Deferral.Should().Be(FilingTextDeferral.NotClean);
        rebuild.Detail.Should().StartWith("Damaged").And.Contain("Cash");
        rebuild.Text.Should().BeNull();
    }

    // The converter puts the third row's 2024 figure under Basis: the cell spanning three rows is filled in before
    // the one spanning two. The detector reads the page through the same converter and sees nothing wrong.
    private const string Segments = """
        <table>
          <tr><td>Region</td><td>Channel</td><td>2026</td><td>2025</td><td>Basis</td><td>2024</td></tr>
          <tr><td>Group</td><td>All</td><td>901</td><td>801</td><td rowspan="3">restated</td><td>701</td></tr>
          <tr><td rowspan="2">North</td><td>Stores</td><td>400</td><td>399</td><td>398</td></tr>
          <tr><td>Online</td><td>501</td><td>401</td><td>301</td></tr>
        </table>
        """;

    private const string StoredSegments = """


        | Region | Channel | 2026 | 2025 | Basis | 2024 |
        | --- | --- | --- | --- | --- | --- |
        | Group | All | 901 | 801 | restated | 701 |
        | North | Stores | 400 | 399 |  | 398 |
        |  | Online | 501 | 401 |  | 301 |
        """;

    [Fact]
    public void Rebuild_FigureUnderAnotherHeading_IsDeferred()
    {
        var page = Release.Replace("</table>", "</table>" + Segments);

        var rebuild = Build().Rebuild(Damaged + StoredSegments, page);

        Converted(page).Should().Contain("|  | Online | 501 | 401 | 301 |  |");
        rebuild.Deferral.Should().Be(FilingTextDeferral.HeadingChanged);
        rebuild
            .Detail.Should()
            .Be("Online: 301 under \"2024\", in the new text under \"Basis\"");
        rebuild.Text.Should().BeNull();
    }

    // Without its own heading a figure reads under the one to its left, in any layout of the older converters.
    [Theory]
    [InlineData("|  |  | December 31, 2025 |", "| Cash | 1,250 | 1,100 |")]
    [InlineData("|  | June 30, 2026 |  |", "| Cash | 1,250 | 1,100 |")]
    [InlineData("|  | June 30, 2026 |  |  |  |", "| Cash | $ | 1,250 | $ | 1,100 |")]
    [InlineData("|  |  |  |", "| Cash | 1,250 | 1,100 |")]
    public void Rebuild_LostHeadingIsFilledIn_IsNoDifference(string headings, string cash)
    {
        var stored = Converted(Release)
            .Replace("|  | June 30, 2026 | December 31, 2025 |", headings)
            .Replace("| Cash | 1,250 | 1,100 |", cash);

        var rebuild = Build().Rebuild(stored, Release);

        rebuild.Deferral.Should().BeNull(rebuild.Detail);
        rebuild.Text.Should().Contain("|  | June 30, 2026 | December 31, 2025 |");
    }

    [Fact]
    public void Rebuild_FiguresInAnotherOrderBesideDamage_IsDeferred()
    {
        const string second =
            "<table><tr><td></td><td>2026</td><td>2025</td></tr><tr><td>Debt</td><td>5,400</td><td>5,900</td></tr></table>";
        var page = Release.Replace("</table>", "</table><p>Debt by year</p>" + second);
        var stored = Converted(page)
            .Replace("| 1,250 |", "|  |")
            .Replace("| 5,400 | 5,900 |", "| 5,900 | 5,400 |");

        var rebuild = Build().Rebuild(stored, page);

        rebuild.Deferral.Should().Be(FilingTextDeferral.FiguresMoved);
        rebuild.Detail.Should().Contain("Debt");
    }

    // The company's name opens the release and stands again over a later part of it.
    [Theory]
    [InlineData("Guidance was raised to $9,100 million for the year.")]
    [InlineData("Guidance was withdrawn for the year.")]
    public void Rebuild_ProseBeforeARepeatedOpeningLine_IsDeferred(string line)
    {
        var page = Release
            .Replace("<p>Revenue grew", "<p>Darden Restaurants, Inc.</p><p>Revenue grew")
            .Replace("<table>", "<p>Darden Restaurants, Inc.</p><table>");
        const string repeated = "Darden Restaurants, Inc.\n\n|";
        var whole = Converted(page);
        var stored = whole
            .Replace("| 1,250 |", "|  |")
            .Replace(repeated, $"{line}\n\n{repeated}");

        var rebuild = Build().Rebuild(stored, page);

        whole.Should().Contain(repeated);
        new FilingTableLossDetector(Normalizer, Converter)
            .Compare(stored, page)
            .StoredOnlyLines.Should()
            .Be(1);
        rebuild.Deferral.Should().Be(FilingTextDeferral.ProseLost);
        rebuild.Detail.Should().Be(line);
    }

    [Theory]
    [InlineData("ex\\_991.htm")]
    [InlineData("EdgarFiling EXHIBIT 99.1")]
    [InlineData("Q3'25 Shareholder Letter")]
    public void Rebuild_TitleNamedByNumbers_IsNoProse(string title)
    {
        var stored = Damaged.Replace("Revenue grew", $"{title}\n\nRevenue grew");

        Build().Rebuild(stored, Release).Deferral.Should().BeNull();
    }

    [Fact]
    public void Rebuild_FiguresRightBeforeAnExhibit_AreNoTitle()
    {
        var stored = Damaged.Replace("Revenue grew", "Guidance is $9,100 million.\n\nRevenue grew");

        Build().Rebuild(stored, Release).Deferral.Should().Be(FilingTextDeferral.ProseLost);
    }

    [Theory]
    [InlineData("The preunaudited part is left out.", FilingTextDeferral.ProseLost)]
    [InlineData("All of it is unaudited and preliminary.", null)]
    public void Rebuild_ShortLineWithinASentence_MustBeWordsOfItsOwn(
        string sentence,
        FilingTextDeferral? deferral
    )
    {
        var page = Release.Replace("<table>", $"<p>{sentence}</p><table>");
        var parts = sentence.Contains("of it is")
            ? "All of it is\n\nUnaudited\n\nand preliminary."
            : $"{sentence}\n\nUnaudited";
        var stored = Converted(page).Replace("| 1,250 |", "|  |").Replace(sentence, parts);

        Build().Rebuild(stored, page).Deferral.Should().Be(deferral);
    }

    private static FilingTextRebuilder Build(ISecDocumentHtmlToMarkdownConverter converter = null)
    {
        converter ??= Converter;
        return new(Normalizer, converter, new FilingTableLossDetector(Normalizer, converter));
    }

    private static string Converted(string html) =>
        Converter.Convert(Normalizer.NormalizeFragment(html));

    private sealed class WholePageConverter : ISecDocumentHtmlToMarkdownConverter
    {
        public string Convert(string html)
        {
            var text = Converter.Convert(html);
            return html.Contains("furnished as") && html.Contains("Revenue grew")
                ? text.Replace("| 1,250 |", "|  |")
                : text;
        }
    }
}
