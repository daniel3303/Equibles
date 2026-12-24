using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.TestSupport;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Which printed unit belongs to a tagged per-share figure. A unit bound to the wrong figure would help store a right
/// one at a hundredth, so whatever is not certain has to read as none.
/// </summary>
public class PrintedPerShareUnitReaderTests
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Eps = EsefPerShareReport.BasicEps;

    [Theory]
    // "Loss per share (cents)" above both rows.
    [InlineData("rainbow-2025", PrintedPerShareUnit.Minor)]
    // "expressed in pence per share" above both rows, the words split between two elements.
    [InlineData("lsl-2024", PrintedPerShareUnit.Minor)]
    // "Basic (p)" in each row.
    [InlineData("zotefoams-2020", PrintedPerShareUnit.Minor)]
    // 84.5p.
    [InlineData("dunelm-2022", PrintedPerShareUnit.Minor)]
    // "Earnings per share, in €".
    [InlineData("akzo-2021", PrintedPerShareUnit.Main)]
    public void Read_FiledReports_EveryFigureTakesTheUnitItsPagePrints(
        string report,
        PrintedPerShareUnit expected
    )
    {
        var figures = Excerpt(report).Where(PerShareUnitIsRead).ToList();

        figures.Should().HaveCountGreaterThanOrEqualTo(4);
        figures.Should().OnlyContain(fact => fact.PrintedUnit == expected);
    }

    // The heading that names the measure is out of reach, so only the row right under "(p)" is certain.
    [Fact]
    public void Read_Hansard2022_OnlyTheRowUnderTheColumnUnitHasOne()
    {
        var figures = Excerpt("hansard-2022");

        figures
            .Where(fact => fact.Tag == Eps)
            .Should()
            .OnlyContain(fact => fact.PrintedUnit == PrintedPerShareUnit.Minor);
        figures
            .Where(fact => fact.Tag == EsefPerShareReport.DilutedEps)
            .Should()
            .OnlyContain(fact => fact.PrintedUnit == PrintedPerShareUnit.None);
    }

    [Theory]
    [InlineData("Earnings per share (p)", "Basic", "", PrintedPerShareUnit.Minor)]
    [InlineData("Earnings per share", "Basic, in US cents", "", PrintedPerShareUnit.Minor)]
    [InlineData("Earnings per share", "Basic", "¢", PrintedPerShareUnit.Minor)]
    [InlineData("Basic earnings per share, pence", "12", "", PrintedPerShareUnit.Minor)]
    [InlineData("Earnings per share (EUR)", "Basic", "", PrintedPerShareUnit.Main)]
    [InlineData("Earnings per share", "Basic €", "", PrintedPerShareUnit.Main)]
    // A main unit anywhere outweighs a minor one.
    [InlineData("Earnings per share (€)", "Basic", "cents", PrintedPerShareUnit.Main)]
    [InlineData("Earnings per share", "Basic", "", PrintedPerShareUnit.None)]
    [InlineData("Growth in per cent", "Basic", "", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "Basic", "per cent", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "Basic", "calculated", PrintedPerShareUnit.None)]
    // A heading in thousands is no per-share unit, and what stands above it belongs to something else.
    [InlineData("Earnings per share (pence)", "€’000", "", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share (pence)", "in € million", "", PrintedPerShareUnit.None)]
    // Another per-share measure.
    [InlineData("Dividend per share (pence)", "Basic", "", PrintedPerShareUnit.None)]
    [InlineData("Net assets per share (p)", "Basic", "", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "Dividend (pence)", "", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share (pence)", "Dividend", "", PrintedPerShareUnit.None)]
    // A main unit after the number outweighs the heading too.
    [InlineData("Earnings per share (pence)", "Basic", "€", PrintedPerShareUnit.Main)]
    // A line with a unit has to say nothing else than the names of an earnings line.
    [InlineData("Resultat par action", "Remuneration in cents", "", PrintedPerShareUnit.None)]
    [InlineData("Resultat par action", "Statutory (pence)", "", PrintedPerShareUnit.None)]
    [InlineData("Result", "Basic and diluted (p)", "", PrintedPerShareUnit.Minor)]
    // A letter that opens a line is a list or footnote mark; alone, it is a column's unit.
    [InlineData("(c) Earnings per share", "Basic", "", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "(c) Basic", "", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "Basic", "c) Diluted", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "Basic", "c", PrintedPerShareUnit.None)]
    [InlineData("(p) Earnings per share", "Basic", "", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "(p) Basic", "", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "Basic", "(p) Prior year", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "Basic", "p) Prior year", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "Basic", "P/E ratio", PrintedPerShareUnit.None)]
    [InlineData("Earnings per share", "(p)", "", PrintedPerShareUnit.Minor)]
    [InlineData("Earnings per share", "Basic", "p", PrintedPerShareUnit.Minor)]
    public void Read_LinesAroundTheFigure(
        string heading,
        string label,
        string after,
        PrintedPerShareUnit expected
    )
    {
        var report = new EsefPerShareReport()
            .Text(heading)
            .Text(label)
            .PerShare(Eps, 2025, "16,9")
            .Text(after);

        Parse(report).Single().PrintedUnit.Should().Be(expected);
    }

    // Columns written one after another: the labels come first, so the last of them stands right above the figures.
    [Fact]
    public void Read_FileOrderIsNotReadingOrder_AnotherMeasureInBetweenLeavesNone()
    {
        var report = new EsefPerShareReport()
            .Text("Earnings per share (€)")
            .Text("Dividend per share (cents)")
            .PerShare(Eps, 2025, "16,9");

        Parse(report).Single().PrintedUnit.Should().Be(PrintedPerShareUnit.None);
    }

    [Theory]
    [InlineData("Statutory (€)", PrintedPerShareUnit.Main)]
    [InlineData("Statutory", PrintedPerShareUnit.None)]
    public void Read_AdjustedLineInAnotherUnitInTheSameBlock_IsNeverTheStatutoryOnes(
        string statutory,
        PrintedPerShareUnit expected
    )
    {
        var report = new EsefPerShareReport()
            .Text("Earnings per share")
            .Text("Adjusted (pence)")
            .Text("17,3")
            .Text(statutory)
            .PerShare(Eps, 2025, "0,17");

        Parse(report).Single().PrintedUnit.Should().Be(expected);
    }

    [Fact]
    public void Read_UnitInRunningTextBetweenTheHeadingAndTheFigure_LeavesNone()
    {
        var report = new EsefPerShareReport()
            .Text("Earnings per share")
            .Text(
                "The Board measures its performance in pence over the whole period and compares the result "
                    + "with that of the previous year on the same basis"
            )
            .PerShare(Eps, 2025, "0,17");

        Parse(report).Single().PrintedUnit.Should().Be(PrintedPerShareUnit.None);
    }

    [Fact]
    public void Read_MoneyFigureBetweenTheHeadingAndTheFigure_LeavesNone()
    {
        var report = new EsefPerShareReport()
            .Text("Earnings per share (pence)")
            .Money(EsefPerShareReport.OwnersProfit, 2025, "141.316", 3)
            .Text("Basic")
            .PerShare(Eps, 2025, "16,9");

        Parse(report)
            .Single(fact => fact.Tag == Eps)
            .PrintedUnit.Should()
            .Be(PrintedPerShareUnit.None);
    }

    private static bool PerShareUnitIsRead(ParsedXbrlFact fact) =>
        Equibles.Sec.FinancialFacts.BusinessLogic.PerShareScale.Judges(fact);

    private static List<ParsedXbrlFact> Excerpt(string report) =>
        EsefInlineXbrlParser.Parse(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "Esef",
                    $"{report}-per-share-excerpt.xhtml"
                )
            )
        );

    private static List<ParsedXbrlFact> Parse(EsefPerShareReport report) =>
        new InlineXbrlParser().Parse(report.Build(Lei));
}
