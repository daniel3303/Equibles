using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Equibles.Sec.BusinessLogic.Normalizers;

namespace Equibles.UnitTests.Sec.Normalizers;

public class HiddenTableCellsTests
{
    [Fact]
    public void Remove_CellGainsContent_KeepsTheOtherSpacer() =>
        CheckChanges(cell => cell.TextContent = "0");

    [Fact]
    public void Remove_CellMovesWithinRow_KeepsTheOtherSpacer() =>
        CheckChanges(cell => cell.ParentElement.AppendChild(cell));

    [Fact]
    public void Remove_NewHiddenCell_KeepsTheOtherSpacer() =>
        CheckChanges(cell => cell.ParentElement.AppendChild(cell.Clone(false)));

    [Fact]
    public void Remove_CellMovesToAnotherTable_KeepsBothTablesSpacers() =>
        CheckChanges(cell => cell.Owner.QuerySelector("#other").AppendChild(cell), moved: true);

    private static void CheckChanges(Action<IElement> change, bool moved = false)
    {
        const string html = """
            <table>
              <tr><td>Metric</td><td style="display:none"></td><td>2025</td></tr>
              <tr><td>Sales</td><td style="display:none"></td><td>50</td></tr>
            </table>
            <table><tr id="other"><td>Cost</td><td style="display:none"></td><td>30</td></tr></table>
            """;
        var cells = new HiddenTableCells(html);
        var parser = new HtmlParser(
            new HtmlParserOptions
            {
                OnCreated = cells.RecordPosition,
                ShouldEmitAttribute = cells.ObserveAttribute,
            }
        );
        var document = parser.ParseDocument(html);
        cells.KeepOriginalCandidates(document);
        var rows = document.QuerySelectorAll("tr");
        change(rows[1].Children[1]);

        cells.Remove(document);

        rows[0].Children.Select(c => c.TextContent).Should().Equal("Metric", "", "2025");
        string[] other = moved ? ["Cost", "", "30", ""] : ["Cost", "30"];
        rows[2].Children.Select(c => c.TextContent).Should().Equal(other);
    }
}
