using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Which printed currency belongs to a tagged per-share figure. The lines are those of filed reports; a report made from
/// a print layout splits its words over elements, a table keeps the unit in another cell.
/// </summary>
public class PrintedPerShareUnitReaderCurrencyTests
{
    [Theory]
    // Clínica Baviera 2023, AQ Group 2023, Agora 2025, Ambea 2025.
    [InlineData("<p>13.042.245 euros (FIGURE euros por acción)</p>", "EUR")]
    [InlineData("<p>en utdelning om FIGURE kr (3,33) per aktie</p>", "DKK ISK NOK SEK")]
    [InlineData("<p>w wysokości FIGURE zł na jedną akcję</p>", "PLN")]
    [InlineData("<p>motsvarande 2,65 (FIGURE) SEK per aktie</p>", "SEK")]
    // CIE Automotive 2024: the word is split over elements.
    [InlineData("<p>de FIGURE<span> </span>eu<span></span>r<span></span>os brutos</p>", "EUR")]
    // Agora 2025: each word is an element of its own.
    [InlineData("<p>FIGURE<span>zł</span> <span>na</span> <span>jedną akcję</span></p>", "PLN")]
    // Hiscox 2023: a dividend in US cents under sterling tags.
    [InlineData(
        "<p>31 December 2022 of FIGURE¢ (net) per share</p>",
        "AUD CAD EUR HKD NZD SGD USD ZAR"
    )]
    [InlineData("<p>Basic (FIGURE)p</p>", "GBP")]
    // Atalaya 2024, Lancashire 2025, Hanza 2023: the nearest print is the figure's.
    [InlineData("<p>dividend of US$FIGURE per share, approximately £0.031</p>", "USD")]
    [InlineData("<p>dividend of $0.15 (approximately £FIGURE) per share</p>", "GBP")]
    [InlineData("<p>om 1,20 SEK (FIGURE) per aktie</p>", "SEK")]
    // Banco Desio 2024: the second column stands after a number.
    [InlineData("<p>Utile base per azione (euro) 0,94 FIGURE</p>", "EUR")]
    public void ReadCurrency_PrintBesideTheFigure_Wins(string line, string expected)
    {
        Read(line).Should().Be(expected);
    }

    [Theory]
    [InlineData("<tr><td>Earnings per share (DKK)</td><td>6</td><td>FIGURE</td></tr>", "DKK")]
    [InlineData(
        "<tr><td>Beneficio por acción (en euros)</td></tr><tr><td>Básico</td><td>FIGURE</td></tr>",
        "EUR"
    )]
    [InlineData(
        "<tr><td></td><td>DKK'000</td></tr><tr><td>Revenue</td><td>12,345</td></tr><tr><td>Basic</td><td>FIGURE</td></tr>",
        "DKK"
    )]
    [InlineData("<tr><td>TSEK</td></tr><tr><td>Resultat per aktie</td><td>FIGURE</td></tr>", "SEK")]
    // Vestas 2022: the row's own unit in lower case beats the kroner of the row above.
    [InlineData(
        "<tr><td>Dividend per share (DKK)</td><td>1</td></tr><tr><td>Dividend (mEUR)</td><td>FIGURE</td></tr>",
        "EUR"
    )]
    // BEWI 2025 prints both currencies one row apart.
    [InlineData(
        "<tr><td>Basic (EUR)</td><td>0.08</td></tr><tr><td>Basic (NOK)</td><td>FIGURE</td></tr>",
        "NOK"
    )]
    public void ReadCurrency_RowLabelOrHeading_IsTheFigures(string rows, string expected)
    {
        Read($"<table>{rows}</table>").Should().Be(expected);
    }

    [Theory]
    // A sentence above the figure, a row about something else and a line naming two currencies say nothing about it.
    [InlineData(
        "<p>The Group borrowed 5 million US dollars in the year.</p><p>Basic</p><p>FIGURE</p>"
    )]
    [InlineData("<p>Loans in USD</p><p>12.5</p><p>Basic</p><p>FIGURE</p>")]
    [InlineData("<p>Earnings per share, EUR and NOK</p><p>FIGURE</p>")]
    [InlineData("<p>Basic</p><p>FIGURE</p>")]
    public void ReadCurrency_NothingPrintedForTheFigure_IsNone(string page)
    {
        Read(page).Should().BeEmpty();
    }

    // Another paragraph states another line's unit, however close it stands. The cell after a figure is its own row's.
    [Theory]
    [InlineData("<p>Dividend US$FIGURE</p><p>EUR million</p>", "USD")]
    [InlineData("<p>Basic</p><p>FIGURE</p><p>EUR million</p>", "")]
    [InlineData("<table><tr><td>Dividend</td><td>FIGURE</td><td>zł</td></tr></table>", "PLN")]
    [InlineData(
        "<table><tr><td>Dividend (US$)</td><td>FIGURE</td><td>EUR</td></tr></table>",
        "USD"
    )]
    public void ReadCurrency_PrintAfterTheFigure_CountsOnlyInItsOwnLine(
        string page,
        string expected
    )
    {
        Read(page).Should().Be(expected);
    }

    // Through the report's parser, which asks for the print of a figure its money does not share a currency with.
    private static string Read(string page)
    {
        const string figure =
            "<ix:nonFraction name=\"ifrs-full:BasicEarningsLossPerShare\" contextRef=\"y2025\" unitRef=\"eps\" "
            + "decimals=\"2\" format=\"ixt:num-comma-decimal\">0,29</ix:nonFraction>";
        var report = new EsefPerShareReport()
            .Text("PAGE")
            .Money("Revenue", 2025, "6")
            .Build("549300JUGBT2EH17X827", "CHF", "AED")
            .Replace("<p>PAGE</p>", page.Replace("FIGURE", figure, StringComparison.Ordinal));
        return string.Join(
            ' ',
            EsefInlineXbrlParser
                .Parse(report)
                .Single(fact => fact.Unit == "AED/shares")
                .PrintedCurrencies.Order(StringComparer.Ordinal)
        );
    }
}
