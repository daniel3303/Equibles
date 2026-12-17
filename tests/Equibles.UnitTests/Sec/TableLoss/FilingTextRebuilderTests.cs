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
