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
        report.LostPeriods.Should().BePositive();
        report
            .Findings.Should()
            .Contain(f =>
                f.Kind == FilingTableLossKind.PeriodLost
                && f.Lost.Any(lost => lost.Contains(period))
            );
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
        Gate(report).Should().Be((0, 0, 0));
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
        finding.Lost.Should().Equal("(in thousands)");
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

    // Rebuilding any of these from the original would lose what only the stored text has.
    [Theory]
    [InlineData(
        "\n\n| | Six months 2026 | Six months 2025 |\n| --- | --- | --- |\n| Revenue | 2,411 | 2,033 |\n| Goodwill | 28,111 | 28,222 |\n| Net loss | (634) | (367) |\n",
        "",
        "",
        1,
        0,
        1
    )]
    [InlineData("", "| Goodwill |", "| Backlog | 6,543 | 6,001 |\n| Goodwill |", 0, 2, 0)]
    [InlineData("", "| Revenue | 1,250 | 1,100 |", "| Revenue | 1,250 | 1,100 | 2,222 |", 0, 1, 0)]
    [InlineData("\n\nGuidance was raised to $9,100 million.", "", "", 0, 0, 1)]
    [InlineData("", "| Goodwill |", "| Goodwill of retail brands |", 0, 0, 1)]
    public void Compare_ContentTheOriginalLacks_IsCountedAndNeverClean(
        string added,
        string from,
        string to,
        int tables,
        int figures,
        int lines
    )
    {
        var stored = Converted(Statement) + added;
        if (from != "")
            stored = stored.Replace(from, to);

        var report = _detector.Compare(stored, Statement);

        report.Outcome.Should().Be(FilingTableLossOutcome.Ambiguous);
        Gate(report).Should().Be((tables, figures, lines));
    }

    // The as-filed page keeps the HTML documents of a submission only.
    [Fact]
    public void Compare_PlainTextExhibitMissingFromTheOriginal_IsCountedAndNeverClean()
    {
        const string submission = """
            <DOCUMENT>
            <TYPE>8-K
            <FILENAME>a.htm
            <TEXT>
            <html><body><p>Item 2.02</p><table><tr><td></td><td>2026</td><td>2025</td></tr><tr><td>Revenue</td><td>1,250</td><td>1,100</td></tr></table></body></html>
            </TEXT>
            </DOCUMENT>
            <DOCUMENT>
            <TYPE>EX-99.1
            <FILENAME>b.htm
            <TEXT>
            <html><body><p>The release</p></body></html>
            </TEXT>
            </DOCUMENT>
            <DOCUMENT>
            <TYPE>EX-99.2
            <FILENAME>c.txt
            <TEXT>
            SUPPLEMENT
            Backlog      6,543   6,001
            </TEXT>
            </DOCUMENT>
            """;
        SecDocumentEnvelopeParser
            .TryBuildAsFiledHtml(submission, "a.htm", out var original)
            .Should()
            .BeTrue();
        var stored = new SecDocumentHtmlToMarkdownConverter().Convert(
            new SecDocumentHtmlNormalizer().Normalize(submission)
        );
        stored.Should().Contain("6,543");

        var report = _detector.Compare(stored, original);

        report.Outcome.Should().Be(FilingTableLossOutcome.Ambiguous);
        report.StoredOnlyLines.Should().BePositive();
    }

    // An older converter wrote each document's title above it, and its own note on the currency.
    [Fact]
    public void Compare_TitleAndCurrencyNoteOfAnOlderConverter_AreNoContent()
    {
        var report = _detector.Compare(
            "EX-99.1\n\n" + Converted(Statement) + "\n\n*All values are in US Dollars.*\n",
            Statement
        );

        report.Outcome.Should().Be(FilingTableLossOutcome.Clean);
    }

    // The sign of a cell does not depend on the figure in the cell before.
    [Fact]
    public void Compare_MinusLostBehindAnotherFigure_IsASignChange()
    {
        var original = Table("|2026|2025", "Revenue|1,250|1,100", "Change|15|-12");

        var report = _detector.Compare(Converted(original).Replace("-12", "12"), original);

        report
            .Findings.Should()
            .ContainSingle(f => f.Kind == FilingTableLossKind.SignChanged)
            .Which.Positions.Should()
            .Equal(2);
    }

    [Fact]
    public void Compare_ParenthesesWrittenAsMinus_IsClean()
    {
        var original = Table("|2026|2025", "Revenue|1,250|1,100", "Loss|(15)|(12)");

        Outcome(original, "| (15) | (12) |", "| -15 | -12 |")
            .Should()
            .Be(FilingTableLossOutcome.Clean);
    }

    // The digits lost stand in the table once more.
    [Theory]
    [InlineData("| Net income | 430 | 512 |\n| Shares", "| Shares")]
    [InlineData("|  | 1,250 | 1,100 |\n", "")]
    public void Compare_RowLostWhoseFiguresStandElsewhere_IsDamaged(string from, string to)
    {
        var original = Table(
            "|June 30, 2026|December 31, 2025",
            "Product|700|600",
            "Service|550|500",
            "|1,250|1,100",
            "Net income|430|512",
            "Adjustments|12|15",
            "Net income|430|512",
            "Shares|90|91",
            "Total revenue|1,250|1,100"
        );

        var report = _detector.Compare(Replaced(Converted(original), from, to), original);

        report.LostFigures.Should().Be(2);
        report.Findings.Should().ContainSingle(f => f.Kind == FilingTableLossKind.RowLost);
    }

    [Theory]
    [InlineData("Nine Months Ended June 30, 2026", "Nine Months Ended", true)]
    [InlineData("Listed on the New York Stock Exchange", "Change", false)]
    public void Compare_HeadingLostUnderProseWithTheSameWords_IsDamaged(
        string prose,
        string heading,
        bool isPeriod
    )
    {
        var original =
            $"<p>{prose}</p>" + Table($"|{heading}|Other", "Revenue|1,250|1,100", "Costs|900|800");

        var report = _detector.Compare(
            Replaced(Converted(original), $"| {heading} |", "|  |"),
            original
        );

        report.LostPeriods.Should().Be(isPeriod ? 1 : 0);
        report.LostHeadings.Should().Be(isPeriod ? 0 : 1);
    }

    [Theory]
    [InlineData("(in thousands)")]
    [InlineData("($ in 000s)")]
    [InlineData("(in $000's)")]
    [InlineData("(One thousand of euros)")]
    public void Compare_ScaleNoteLostBelowATableWithItsOwn_CountsTheScale(string note)
    {
        var first = $"<p>{note}</p>" + Table("|2026|2025", "Revenue|1,250|1,100", "Costs|900|800");
        // Prose with an amount in the same scale says nothing about the table's.
        var second =
            "<p>Cash was $5 thousand higher.</p>"
            + $"<p>{note}</p>"
            + Table("|2026|2025", "Cash|5,250|5,100", "Debt|7,900|7,800");
        var stored = Converted(first) + "\n\n" + Replaced(Converted(second), note, "");

        var report = _detector.Compare(stored, first + second);

        report.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        report.LostScales.Should().Be(1);
        report.LostFigures.Should().Be(0);
    }

    [Fact]
    public void Compare_AmountWithAScaleWordLostFromTheFirstRow_CountsItsFigures()
    {
        var original = Table(
            "Guidance|Current|Prior",
            "Revenue|$1.2 billion to $1.3 billion|$1.1 billion to $1.2 billion",
            "EPS|1.25|1.10"
        );

        _detector
            .Compare(Replaced(Converted(original), "$1.2 billion to $1.3 billion", ""), original)
            .LostFigures.Should()
            .Be(2);
    }

    [Fact]
    public void Compare_AmountLostFromABulletAboveTheFirstRowOfAmounts_CountsItsFigures()
    {
        var original = Table(
            "•|A $2.3 million decrease in prescription revenue",
            "•|A $2.0 million decrease in contract revenue",
            "Total|1,250"
        );

        var report = _detector.Compare(
            Replaced(Converted(original), "A $2.3 million decrease in prescription revenue", ""),
            original
        );

        report.LostFigures.Should().Be(1);
        report.LostScales.Should().Be(0);
    }

    [Fact]
    public void Compare_TableLostWhoseSmallNumbersStandElsewhere_CountsItsFigures()
    {
        var first = Table("|2026|2025", "Stores|5|6", "Units|7|8");
        var second = Table("|2026|2025", "Other|5|6", "More|7|8", "Third|5|7");

        var report = _detector.Compare(Converted(first), first + "<p>Other</p>" + second);

        report.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        report.LostFigures.Should().Be(6);
    }

    [Theory]
    [InlineData("| Revenue | 1,250", "|  | 1,250", 1)]
    [InlineData(
        "| Revenue | 1,250 | 1,100 |\n| Costs |",
        "| Costs | 1,250 | 1,100 |\n| Revenue |",
        2
    )]
    public void Compare_LabelLostOrSwapped_IsDamaged(string from, string to, int labels)
    {
        var original = Table("|2026|2025", "Revenue|1,250|1,100", "Costs|900|800");

        var report = _detector.Compare(Replaced(Converted(original), from, to), original);

        report.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        report.LostLabels.Should().Be(labels);
        report.LostFigures.Should().Be(0);
    }

    [Fact]
    public void Compare_FigureLostFromATableWithTheLabelLast_IsDamaged()
    {
        var original = Table("1,250|Revenue", "12%|Growth", "430|Net income");

        _detector
            .Compare(Converted(original).Replace("1,250", "").Replace("12%", ""), original)
            .LostFigures.Should()
            .Be(2);
    }

    [Theory]
    [InlineData("| Impairment | 250 |  |", "| Impairment |  | 250 |", "Ambiguous")]
    [InlineData("| 2026 | 2025 |", "| 2025 | 2026 |", "Ambiguous")]
    [InlineData("1.25", "125", "Damaged")]
    [InlineData("12%", "12", "Damaged")]
    [InlineData("|  | GAAP | Adjusted |\n", "", "Damaged")]
    [InlineData("up 7% on", "up 7 on", "Damaged")]
    public void Compare_SmallerLosses_AreNotClean(string from, string to, string outcome)
    {
        var original = Table(
            "|2026|2025",
            "Revenue|1,250|1,100",
            "Impairment|250|",
            "EPS|1.25|1.10",
            "|GAAP|Adjusted",
            "Costs|900|800",
            "Margin|12%|12 bps",
            "Orders were up 7% on the year before"
        );

        Outcome(original, from, to).ToString().Should().Be(outcome);
    }

    [Theory]
    [InlineData("Adjusted EBITDA(1) |", "Adjusted EBITDA |")]
    [InlineData("Adjusted EBITDA(1) |", "Adjusted EBITDA 1 |")]
    // The table goes on as a second one, under the same headings.
    [InlineData(
        "| Costs &",
        "\n|  | June 30, 2026 | December 31, 2025 |\n| --- | --- | --- |\n| Costs &"
    )]
    [InlineData("| Costs &", "| Costs &amp;")]
    public void Compare_OtherWaysToWriteTheSameTable_AreClean(string from, string to)
    {
        var original = Table(
            "|June 30, 2026|December 31, 2025",
            "Revenue|1,250|1,100",
            "Adjusted EBITDA(1)|300|200",
            "Costs &amp; other|900|800",
            "Net income|350|300"
        );

        Outcome(original, from, to).Should().Be(FilingTableLossOutcome.Clean);
    }

    [Fact]
    public void Compare_DateCaptionStoredAboveItsTable_IsClean()
    {
        var original = Table("June 30, 2026", "|Actual|Plan", "Revenue|1,250|1,100");
        var stored = Converted(original);
        var table = Converted(Table("|Actual|Plan", "Revenue|1,250|1,100"));
        stored.Should().Contain("June 30, 2026");

        _detector
            .Compare("June 30, 2026\n\n" + table, original)
            .Outcome.Should()
            .Be(FilingTableLossOutcome.Clean);
    }

    // 4,001 rows with a figure lost in the first and last, so nothing is paired without matching.
    [Fact]
    public void Compare_MoreRowsThanCanBeMatched_IsNotComparedAndSaysWhy()
    {
        var rows = Enumerable
            .Range(0, 4_001)
            .Select(i => $"| Property {i} | {i + 5_000} |")
            .ToList();
        var text = new FilingText(string.Join('\n', rows));
        rows[0] = "| Property 0 |  |";
        rows[^1] = "| Property 4000 |  |";

        var report = new FilingTextComparison(
            [text],
            new FilingText(string.Join('\n', rows))
        ).Report();

        report.Outcome.Should().Be(FilingTableLossOutcome.NotCompared);
        report.Reason.Should().Contain("too many rows");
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

    private static (int Tables, int Figures, int Lines) Gate(FilingTableLossReport report) =>
        (report.StoredOnlyTables, report.StoredOnlyFigures, report.StoredOnlyLines);

    private static string Table(params string[] rows) =>
        $"<table>{string.Concat(rows.Select(row => $"<tr>{string.Concat(row.Split('|').Select(cell => $"<td>{cell}</td>"))}</tr>"))}</table>";

    private FilingTableLossOutcome Outcome(string original, string from, string to) =>
        _detector.Compare(Replaced(Converted(original), from, to), original).Outcome;

    private static string Replaced(string text, string from, string to)
    {
        text.Should().Contain(from);
        return text.Replace(from, to);
    }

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
