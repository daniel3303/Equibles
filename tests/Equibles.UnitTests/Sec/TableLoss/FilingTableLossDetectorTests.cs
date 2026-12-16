using Equibles.Sec.BusinessLogic;
using Equibles.Sec.BusinessLogic.TableLoss;
using Equibles.Sec.Data.Models;

namespace Equibles.UnitTests.Sec.TableLoss;

/// <summary>
/// The recorded filings (see Sec/Fixtures/README.md) pair a table as filed with the text an earlier converter stored
/// for it. The made-up tables cover the losses no recorded filing shows on its own.
/// </summary>
public class FilingTableLossDetectorTests
{
    private readonly FilingTableLossDetector _detector = new(
        new SecDocumentHtmlNormalizer(),
        new SecDocumentHtmlToMarkdownConverter()
    );

    [Theory]
    [InlineData("fifth-third", "Cash and due from banks", "3009")]
    [InlineData("diamondback", "Lease operating expenses, including workovers", "5.90", "6.40")]
    [InlineData("legence", "Consolidated Revenues", "737642", "548215", "189427")]
    [InlineData("itt", "Goodwill", "3787.9")]
    [InlineData("organogenesis", "Net product revenue", "-29455")]
    [InlineData("slr-investment", "Net Portfolio Activity", "-44.7")]
    [InlineData("msg-entertainment", "Operating Income", "-11.2", "2.3")]
    [InlineData("darden", "Olive Garden", "297.3")]
    public void Compare_RecordedFilingThatLostFigures_NamesTheRowAndTheFigures(
        string name,
        string row,
        params string[] lost
    )
    {
        var report = Recorded(name);

        report.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        report.LostFigures.Should().BePositive();
        report
            .Findings.Should()
            .ContainSingle(f => f.Kind == FilingTableLossKind.FiguresLost && f.Row == row)
            .Which.Lost.Should()
            .Equal(lost);
        report.Findings.Should().OnlyContain(f => f.Exhibit == "EX-99.1");
    }

    // Every amount is there, but the current period's column no longer says which date it is.
    [Theory]
    [InlineData("icf", "2025")]
    [InlineData("montauk", "2025")]
    public void Compare_RecordedFilingThatLostOnlyAPeriod_IsDamagedWithNoFigureLost(
        string name,
        string period
    )
    {
        var report = Recorded(name);

        report.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        report.LostFigures.Should().Be(0);
        report.LostHeadings.Should().BePositive();
        report
            .Findings.Should()
            .OnlyContain(f => f.Kind == FilingTableLossKind.HeadingLost)
            .And.Contain(f => f.Lost.Contains(period));
    }

    [Theory]
    [InlineData("coastal-financial")]
    [InlineData("park-ohio")]
    [InlineData("newamsterdam")]
    [InlineData("janux")]
    [InlineData("abbott")]
    [InlineData("draftkings")]
    [InlineData("tapestry")]
    [InlineData("willis-lease")]
    public void Compare_RecordedFilingThatDiffersOnlyInFormatting_IsClean(string name)
    {
        var report = Recorded(name);

        report.Findings.Should().BeEmpty();
        report.StoredOnlyTables.Should().Be(0);
        report.Tables.Should().BePositive();
        report.Outcome.Should().Be(FilingTableLossOutcome.Clean);
    }

    [Fact]
    public void Compare_TextOfTodaysConverter_IsClean()
    {
        _detector
            .Compare(Converted(Statement), Statement)
            .Outcome.Should()
            .Be(FilingTableLossOutcome.Clean);
    }

    // Both columns state 28,772, so the figure is still in the row after one is gone.
    [Fact]
    public void Compare_OneOfTwoEqualFiguresLost_IsDamaged()
    {
        var finding = SingleFinding(
            Converted(Statement).Replace("| 28,772 | 28,772 |", "|  | 28,772 |")
        );

        finding.Kind.Should().Be(FilingTableLossKind.FiguresLost);
        finding.Row.Should().Be("Goodwill");
        finding.Lost.Should().Equal("28772");
    }

    [Fact]
    public void Compare_ParenthesesLost_IsASignChange()
    {
        var finding = SingleFinding(Converted(Statement).Replace("(512)", "512"));

        finding.Kind.Should().Be(FilingTableLossKind.SignChanged);
        finding.Row.Should().Be("Net loss");
        finding.Positions.Should().Equal(2);
    }

    [Fact]
    public void Compare_ScaleNoteLost_IsDamaged()
    {
        var finding = SingleFinding(Converted(Statement).Replace("(in thousands)", ""));

        finding.Kind.Should().Be(FilingTableLossKind.ScaleLost);
        finding.Lost.Should().Equal("thousands");
    }

    [Fact]
    public void Compare_RowLost_NamesTheRow()
    {
        var finding = SingleFinding(Without(Converted(Statement), "Goodwill"));

        finding.Kind.Should().Be(FilingTableLossKind.RowLost);
        finding.Row.Should().Be("Goodwill");
    }

    [Fact]
    public void Compare_TableLost_IsDamaged()
    {
        var report = _detector.Compare("The release.", Statement);

        report.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        report.Findings.Should().ContainSingle(f => f.Kind == FilingTableLossKind.TableLost);
    }

    // The figures are all there in another order, which a rebuild would change but nothing proves wrong.
    [Fact]
    public void Compare_FiguresInAnotherOrder_IsAmbiguous()
    {
        var report = _detector.Compare(
            Converted(Statement).Replace("| 1,250 | 1,100 |", "| 1,100 | 1,250 |"),
            Statement
        );

        report.Outcome.Should().Be(FilingTableLossOutcome.Ambiguous);
        report
            .Findings.Should()
            .ContainSingle()
            .Which.Kind.Should()
            .Be(FilingTableLossKind.FiguresMoved);
    }

    // Rebuilding this text from the original would lose a table, so the original does not prove it whole.
    [Fact]
    public void Compare_StoredTableAbsentFromTheOriginal_IsAmbiguous()
    {
        var report = _detector.Compare(
            Converted(Statement)
                + "\n\n| Guidance | Low | High |\n| --- | --- | --- |\n| Capital spending | 75 | 95 |\n",
            Statement
        );

        report.Outcome.Should().Be(FilingTableLossOutcome.Ambiguous);
        report.StoredOnlyTables.Should().Be(1);
    }

    // Labelled by a date, the row stands among the headings, yet what it lost is an amount.
    [Fact]
    public void Compare_AmountLostFromARowLabelledByADate_CountsAsAFigure()
    {
        const string original = """
            <table>
              <tr><td>As of</td><td>Assets</td><td>Debt</td></tr>
              <tr><td>6/30/2026</td><td>$14.7</td><td>$23.1</td></tr>
              <tr><td>Share of total</td><td>27.3%</td><td>42.9%</td></tr>
            </table>
            """;

        var report = _detector.Compare(Converted(original).Replace("$14.7", ""), original);

        report.LostFigures.Should().Be(1);
        report.LostHeadings.Should().Be(0);
    }

    private const string Statement = """
        <section data-asfiled-type="EX-99.1">
        <p>(in thousands)</p>
        <table>
          <tr><td></td><td>June 30, 2026</td><td>December 31, 2025</td></tr>
          <tr><td>Revenue</td><td>1,250</td><td>1,100</td></tr>
          <tr><td>Goodwill</td><td>28,772</td><td>28,772</td></tr>
          <tr><td>Net loss</td><td>(430)</td><td>(512)</td></tr>
        </table>
        </section>
        """;

    private FilingTableLossFinding SingleFinding(string stored)
    {
        stored.Should().NotBe(Converted(Statement));
        var report = _detector.Compare(stored, Statement);
        report.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        return report.Findings.Should().ContainSingle().Which;
    }

    private FilingTableLossReport Recorded(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", "TableLoss", name);
        return _detector.Compare(File.ReadAllText(path + ".md"), File.ReadAllText(path + ".html"));
    }

    private static string Converted(string html) =>
        new SecDocumentHtmlToMarkdownConverter().Convert(
            new SecDocumentHtmlNormalizer().NormalizeFragment(html)
        );

    private static string Without(string text, string row) =>
        string.Join('\n', text.Split('\n').Where(line => !line.Contains(row)));
}
