using AngleSharp.Html.Parser;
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

    [Fact]
    public void Read_PolishStatement_BothYearsTakeEachLinesOwnUnit()
    {
        var figures = Excerpt("greenx-2026-pl");

        figures.Should().HaveCount(4);
        figures
            .Should()
            .OnlyContain(fact =>
                fact.PrintedUnit == PrintedPerShareUnit.Minor
                && fact.FiledScale == 0
                && fact.Unit == "AUD/shares"
                && fact.Dimensions.Count == 0
            );
        figures
            .Select(fact => (fact.Tag, fact.PeriodEnd.Year, fact.Value))
            .Should()
            .BeEquivalentTo([
                (Eps, 2026, -4.10m),
                (Eps, 2025, -2.14m),
                (EsefPerShareReport.DilutedEps, 2026, -4.10m),
                (EsefPerShareReport.DilutedEps, 2025, -2.14m),
            ]);
    }

    private const string Loss = "Podstawowa strata na 1 akcję (w centach na 1 akcję)";
    private const string Profit = "Podstawowy zysk na 1 akcję (w centach na 1 akcję)";

    [Theory]
    [InlineData("pl", "AUD", Loss, PrintedPerShareUnit.Minor)]
    [InlineData("PL-pl", "EUR", Profit, PrintedPerShareUnit.Minor)]
    [InlineData(
        "PL",
        "USD",
        "Podstawowa  strata na 1 akcję (w centach na 1 akcję)",
        PrintedPerShareUnit.Minor
    )]
    [InlineData("", "AUD", Loss, PrintedPerShareUnit.None)]
    [InlineData("en", "AUD", Loss, PrintedPerShareUnit.None)]
    [InlineData("pl-US", "AUD", Loss, PrintedPerShareUnit.None)]
    [InlineData("pl", "PLN", Loss, PrintedPerShareUnit.None)]
    [InlineData("pl", "GBP", Loss, PrintedPerShareUnit.None)]
    [InlineData("pl", "JPY", Loss, PrintedPerShareUnit.None)]
    [InlineData(
        "pl",
        "AUD",
        "Podstawowa strata na 1 akcję (w procentach na 1 akcję)",
        PrintedPerShareUnit.None
    )]
    [InlineData(
        "pl",
        "AUD",
        "Rozwodniona strata na 1 akcję (w centach na 1 akcję)",
        PrintedPerShareUnit.None
    )]
    [InlineData("pl", "AUD", "Podstawowa strata na 1 akcję (w dolarach)", PrintedPerShareUnit.None)]
    [InlineData(
        "pl",
        "AUD",
        "Dywidenda na 1 akcję (w centach na 1 akcję)",
        PrintedPerShareUnit.None
    )]
    [InlineData(
        "pl",
        "AUD",
        "Aktywa netto na 1 akcję (w centach na 1 akcję)",
        PrintedPerShareUnit.None
    )]
    [InlineData("pl", "AUD", "Skorygowana " + Loss, PrintedPerShareUnit.None)]
    [InlineData("pl", "AUD", Loss + " (w AUD)", PrintedPerShareUnit.None)]
    [InlineData("pl", "AUD", Loss + " (w tysiącach)", PrintedPerShareUnit.None)]
    [InlineData(
        "pl",
        "AUD",
        "Podstawowa <span>strata</span> na 1 akcję (w centach na 1 akcję)",
        PrintedPerShareUnit.None
    )]
    public void Read_PolishLabel_RequiresLanguageCurrencyAndWholeMeasure(
        string language,
        string currency,
        string label,
        PrintedPerShareUnit expected
    )
    {
        var row = $"<tr><td>{label}</td><td>13</td><td>FIGURE</td></tr>";

        ReadRow(row, language, currency).Should().Be(expected);
    }

    [Theory]
    [InlineData("<tr xml:lang='en'><td>LABEL</td><td>FIGURE</td></tr>")]
    [InlineData("<tr><td xml:lang='en'>LABEL</td><td>FIGURE</td></tr>")]
    [InlineData("<tr><td>LABEL</td><td xml:lang='en'>FIGURE</td></tr>")]
    [InlineData("<tr><th>LABEL</th></tr><tr><td>FIGURE</td></tr>")]
    [InlineData("<tr><td>LABEL</td><td>13.7</td><td>FIGURE</td></tr>")]
    [InlineData("<tr><td>LABEL</td><td>mln</td><td>FIGURE</td></tr>")]
    [InlineData("<tr><td>LABEL</td><td>13</td><td>14</td><td>FIGURE</td></tr>")]
    [InlineData("<tr><td>LABEL</td><td>FIGURE w dolarach</td></tr>")]
    [InlineData("<tr><td>LABEL</td><td>FIGURE</td><td>w euro</td></tr>")]
    [InlineData("<tr><td>LABEL</td><td>FIGURE</td><td>zł</td></tr>")]
    [InlineData(
        "<tr><td>LABEL</td><td><ix:nonFraction name='ifrs-full:ProfitLoss'>1</ix:nonFraction></td><td>FIGURE</td></tr>"
    )]
    [InlineData(
        "<tr><td>LABEL</td><td>FIGURE</td><td><ix:nonFraction name='ifrs-full:BasicEarningsLossPerShare' unitRef='usd'>1</ix:nonFraction></td></tr>"
    )]
    [InlineData(
        "<tr><td>LABEL</td><td>FIGURE</td><td><ix:nonFraction name='ifrs-full:BasicEarningsLossPerShare' unitRef='eps'>1 zł</ix:nonFraction></td></tr>"
    )]
    [InlineData("<tr hidden='hidden'><td>LABEL</td><td>FIGURE</td></tr>")]
    [InlineData("<tr><td><span style='display: none'>LABEL</span></td><td>FIGURE</td></tr>")]
    [InlineData("<tr><td>LABEL</td><td><ix:hidden>FIGURE</ix:hidden></td></tr>")]
    public void Read_AnotherRowHiddenTextOrAmbiguousColumns_GiveNoPolishProof(string row)
    {
        ReadRow(row.Replace("LABEL", Loss)).Should().Be(PrintedPerShareUnit.None);
    }

    [Theory]
    [InlineData(Eps, "-2")]
    [InlineData(Eps, "3")]
    [InlineData(EsefPerShareReport.DilutedEps, "0")]
    [InlineData(EsefPerShareReport.Dividend, "0")]
    [InlineData("BasicEarningsLossPerShareFromContinuingOperations", "0")]
    public void Read_PolishLabel_RequiresTheExactLineWithoutScaling(string tag, string scale)
    {
        ReadRow($"<tr><td>{Loss}</td><td>FIGURE</td></tr>", tag: tag, scale: scale)
            .Should()
            .Be(PrintedPerShareUnit.None);
    }

    [Theory]
    [InlineData("AUD", PrintedPerShareUnit.Main)]
    [InlineData("cents", PrintedPerShareUnit.Minor)]
    public void Read_ExistingUnitAfterTheFigure_WinsOverThePolishFallback(
        string suffix,
        PrintedPerShareUnit expected
    )
    {
        ReadRow($"<tr><td>{Loss}</td><td>FIGURE {suffix}</td></tr>").Should().Be(expected);
    }

    private static PrintedPerShareUnit ReadRow(
        string row,
        string language = "pl",
        string currency = "AUD",
        string tag = Eps,
        string scale = "0"
    )
    {
        var lang = language == "" ? "" : $"xml:lang='{language}'";
        var figure =
            $"<ix:nonFraction name='ifrs-full:{tag}' contextRef='y2026' unitRef='eps' "
            + $"scale='{scale}' format='ixt:num-comma-decimal'>4,10</ix:nonFraction>";
        var table = $"<table {lang}>{row.Replace("FIGURE", figure)}</table>";
        using var document = new HtmlParser().ParseDocument(table);
        var fact = document.QuerySelector("[unitref]");

        return PrintedPerShareUnitReader.Read(fact, tag, currency + "/shares");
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
