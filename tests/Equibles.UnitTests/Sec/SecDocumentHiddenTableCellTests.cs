using AngleSharp.Html.Parser;
using Equibles.Sec.BusinessLogic;

namespace Equibles.UnitTests.Sec;

public class SecDocumentHiddenTableCellTests
{
    private readonly SecDocumentHtmlNormalizer _sut = new();

    [Theory]
    [InlineData("", "&nbsp;")]
    [InlineData("&nbsp;", "")]
    public void NormalizeFragment_MixedHiddenBlanks_KeepsBothYearsAligned(
        string header,
        string data
    )
    {
        var html = $"""
            <table><tr><th>Metric</th><td style="display:none">{header}</td><th>2025</th><th>2026</th></tr>
            <tr><td>Sales</td><td style="display:none">{data}</td><td>50</td><td>60</td></tr></table>
            """;

        TableLines(_sut.NormalizeFragment(html))
            .Should()
            .Equal("| Metric | 2025 | 2026 |", "| --- | --- | --- |", "| Sales | 50 | 60 |");
    }

    [Theory]
    [InlineData("<td id='note' style='display:none'></td>")]
    [InlineData("<td style='display:none'><a name='note'></a></td>")]
    [InlineData("<td style='display:none'><!-- note --></td>")]
    [InlineData("<td style='display:none'><span /></td>")]
    [InlineData("<td style='display:none'><ix:header>Metadata</ix:header></td>")]
    [InlineData("<td style='color:red; DISPLAY : None !important'></td>")]
    [InlineData("<td style='display:none;display:table-cell'></td>")]
    [InlineData("<td style='display:table-cell;display:none'></td>")]
    [InlineData("<td style='display:none' STYLE='display:table-cell'></td>")]
    [InlineData("<td style='display:table-cell' STYLE='display:none'></td>")]
    [InlineData("<td style='' data-note='>' STYLE='display&#58;none'></td>")]
    [InlineData("<td style='display:/**/none'></td>")]
    [InlineData("<td style='display:none'>0</td>", "0")]
    public void Normalize_MixedHiddenCells_PreservesTheSharedColumn(string cell, string value = "")
    {
        var submission = $"""
            <DOCUMENT>
            <TYPE>10-Q
            <FILENAME>report.htm
            <TEXT>
            <table>
              <tr><th>Metric</th><td style="display:none"></td><th>2025</th><th>2026</th></tr>
              <tr><td>Sales</td>{cell}<td>50</td><td>60</td></tr>
            </table>
            </TEXT>
            </DOCUMENT>
            """;

        var lines = TableLines(_sut.Normalize(submission)).ToArray();

        lines[0]
            .Should()
            .Be(value == "" ? "| Metric | 2025 | 2026 |" : "| Metric |  | 2025 | 2026 |");
        lines[2]
            .Should()
            .Be(value == "" ? "| Sales | 50 | 60 |" : $"| Sales | {value} | 50 | 60 |");
    }

    [Theory]
    [InlineData("style='display:none'")]
    [InlineData("style='width:1px;display:none'")]
    [InlineData("style='display:table-row' STYLE='display:none'")]
    public void NormalizeFragment_HiddenRow_LeavesTheTableToExistingCleanup(string style)
    {
        var html = $"""
            <table>
              <tr><th>Metric</th><td style="display:none"></td><th>2025</th><th>2026</th></tr>
              <tr {style}><td>Sales</td><td></td><td>50</td><td>60</td></tr>
            </table>
            """;

        TableLines(_sut.NormalizeFragment(html))
            .Should()
            .Equal("| Metric | 2025 | 2026 |", "| --- | --- | --- |", "| Sales | 50 | 60 |");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NormalizeFragment_MixedAndSimpleTables_HandleTheirOwnCells(
        bool nested,
        bool mixedOutside
    )
    {
        const string simple = """
            <tr id="simple"><td>North</td><td style="display:none" colspan="2"/><td>10</td></tr>
            <tr><td>South</td><td>20</td></tr>
            """;
        const string mixed = """
            <tr id="mixed"><td>East</td><td style="display:none"></td><td>30</td></tr>
            <tr><td>West</td><td style="display:none">7</td><td>40</td></tr>
            """;
        var (outer, inner) = mixedOutside ? (mixed, simple) : (simple, mixed);
        var html = nested
            ? $"<table>{outer}<tr><td><table>{inner}</table></td></tr></table>"
            : $"<table>{outer}</table><table>{inner}</table>";

        var result = new HtmlParser().ParseDocument(_sut.NormalizeFragment(html));

        result
            .QuerySelector("#simple")
            .Children.Select(c => c.TextContent)
            .Should()
            .Equal("North", "10");
        result
            .QuerySelector("#mixed")
            .Children.Select(c => c.TextContent)
            .Should()
            .Equal("East", "", "30");
    }

    [Fact]
    public void NormalizeAndConvert_UnevenHiddenSpans_KeepEachRangeUnderItsOwnYear()
    {
        // Both rows span 18 visible columns. Counting the four and five hidden cells puts
        // the first forecast under the second forecast's year.
        const string hidden = "<td colspan='3' style='display:none'></td>";
        var html = $"""
            <table>
              <tr><td colspan="3">Metric</td>{hidden}<td colspan="3">FY 2025</td>
                  <td colspan="3">Change</td>{hidden}<td colspan="4">FY 2026</td>
                  {hidden}<td colspan="5">FY 2027</td>{hidden}</tr>
              <tr><td colspan="3">Sales</td>{hidden}<td colspan="3">$50</td>
                  {hidden}<td colspan="3">+2%</td>{hidden}{hidden}
                  <td>≈</td><td colspan="3">$52–$54</td>
                  <td colspan="3">≈</td><td colspan="2">$57–$60</td>{hidden}</tr>
            </table>
            """;

        TableLines(_sut.NormalizeFragment(html))
            .Should()
            .Equal(
                "| Metric | FY 2025 | Change | FY 2026 |  | FY 2027 |  |",
                "| --- | --- | --- | --- | --- | --- | --- |",
                "| Sales | $50 | +2% | ≈ | $52–$54 | ≈ | $57–$60 |"
            );
    }

    [Fact]
    public void NormalizeAndConvert_SegmentComparison_PreservesVisibleSpansBlanksAndZeros()
    {
        const string hidden =
            "<TH STYLE=' \tDisPlay \r\n: NONE\f; ' colspan=2 rowspan='2'> \t\n\f</TH>";
        var html = $"""
            <table>
              <tr><th>Segment</th>{hidden}<th>Measure</th><th>Q2</th><th>Year</th></tr>
              <tr><td rowspan="2">West</td><td>Profit</td><td>−$10</td><td>$0</td></tr>
              <tr><td>Growth</td><td></td><td>+8%</td></tr>
              <tr><td>East</td><td>Profit</td><td>($6)</td><td>$12</td></tr>
            </table>
            """;

        TableLines(_sut.NormalizeFragment(html))
            .Should()
            .Equal(
                "| Segment | Measure | Q2 | Year |",
                "| --- | --- | --- | --- |",
                "| West | Profit | −$10 | $0 |",
                "|  | Growth |  | +8% |",
                "| East | Profit | ($6) | $12 |"
            );
    }

    [Fact]
    public void Normalize_RowEmptiedWithinAVisibleRowspan_StillCountsTowardTheSpan()
    {
        // Removing the entire row before expanding the visible rowspan would push South to the right.
        const string submission = """
            <DOCUMENT>
            <TYPE>10-Q
            <FILENAME>report.htm
            <TEXT>
            <table>
              <tr><th>Segment</th><th>Sales</th></tr>
              <tr><td rowspan="2">North</td><td>12</td></tr>
              <tr><td style="display:none" rowspan="2"></td></tr>
              <tr><td>South</td><td>9</td></tr>
            </table>
            </TEXT>
            </DOCUMENT>
            """;

        TableLines(_sut.Normalize(submission))
            .Should()
            .Equal("| Segment | Sales |", "| --- | --- |", "| North | 12 |", "| South | 9 |");
    }

    [Theory]
    [InlineData("<td></td>")]
    [InlineData("<td class='hidden'></td>")]
    [InlineData("<td class='hidden' style='display:none'></td>")]
    [InlineData("<td id='target' style='display:none'></td>")]
    [InlineData("<td style='display:none' title='note'></td>")]
    [InlineData("<td style='display:none' STYLE='display:table-cell'></td>")]
    [InlineData("<td colspan=1 style='display:none' COLSPAN='2'></td>")]
    [InlineData("<td style='display:none' rowspan='0'></td>")]
    [InlineData("<td style='display:none' rowspan='01'></td>")]
    [InlineData("<td style='display:none' rowspan='1001'></td>")]
    [InlineData("<td style='display:none' colspan='+1'></td>")]
    [InlineData("<td style=display:none></td>")]
    [InlineData("<td style='display:none'rowspan=1></td>")]
    [InlineData("<td style='visibility:hidden'></td>")]
    [InlineData("<td style='display:table-cell'></td>")]
    [InlineData("<td style='display:none!important'></td>")]
    [InlineData("<td style='display:none;display:block'></td>")]
    [InlineData("<td style='display:none;display:none'></td>")]
    [InlineData("<td style='display:none;color:red'></td>")]
    [InlineData("<td style='display:none;;'></td>")]
    [InlineData("<td style='display:/* comment */none'></td>")]
    [InlineData("<td style='display:var(--none)'></td>")]
    [InlineData("<td style='display:n\\6f ne'></td>")]
    [InlineData("<td style='--display:none'></td>")]
    [InlineData("<td style='display:none-more'></td>")]
    [InlineData("<td style='display:&nbsp;none'></td>")]
    [InlineData("<td style='display:none'>&nbsp;</td>")]
    [InlineData("<td style='display:none'>&#8203;</td>")]
    [InlineData("<td style='display:none'><!-- note --></td>")]
    [InlineData("<td style='display:none'><a name='note'></a></td>")]
    [InlineData("<td style='display:none'><img src='check.png'></td>")]
    [InlineData("<td style='display:none'><span></span></td>")]
    [InlineData("<td style='display:none'><ix:header>Metadata</ix:header></td>")]
    [InlineData("<td style='display:none'>0</td>", "0")]
    [InlineData("<td style='display:none'>–</td>", "–")]
    [InlineData("<td style='display:none'><span>14</span></td>", "14")]
    [InlineData("<td style='display:none'><table><tr><td>15</td></tr></table></td>", "15")]
    public void NormalizeFragment_ContentOrUncertainVisibility_KeepsTheColumn(
        string cell,
        string expected = ""
    )
    {
        var html = $$"""
            <style>.hidden { display: none }</style>
            <table>
              <tr><th>Segment</th><th>Q2</th><th>Year</th></tr>
              <tr><td>West</td>{{cell}}<td>12</td></tr>
            </table>
            """;

        var normalized = _sut.NormalizeFragment(html);

        var row = new HtmlParser().ParseDocument(normalized).QuerySelectorAll("tr")[1];
        row.Children.Select(c => c.TextContent).Should().Equal("West", expected, "12");
    }

    private static IEnumerable<string> TableLines(string normalized) =>
        new SecDocumentHtmlToMarkdownConverter()
            .Convert(normalized)
            .Split('\n')
            .Where(line => line.StartsWith('|'));
}
