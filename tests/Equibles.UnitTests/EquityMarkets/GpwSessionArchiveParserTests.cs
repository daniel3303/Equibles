using System.Net;
using Equibles.Integrations.Gpw.SessionResults;
using Equibles.UnitTests.DelayedTrades;

namespace Equibles.UnitTests.EquityMarkets;

/// <summary>
/// Contract: the session archive page is read whole into one row per line (ISIN, currency, Polish-number prices,
/// change, volume, trades), a line that did not trade is returned as not traded, a date without a session reads as
/// none, and a truncated page or a page naming another date is refused.
/// </summary>
public class GpwSessionArchiveParserTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "EquityMarkets", "Gpw", name)
        );

    [Fact]
    public void Read_ReadsPolishNumbersOfEveryRow()
    {
        var rows = GpwSessionArchiveParser.Read(
            Fixture("archive.2026-10-05.excerpt.html"),
            new DateOnly(2026, 10, 5)
        );

        rows.Should().HaveCount(5);
        var orlen = rows.Single(row => row.Isin == "PLPKN0000018");
        orlen.Currency.Should().Be("PLN");
        orlen.Open.Should().Be(145.80m);
        orlen.High.Should().Be(149.96m);
        orlen.Low.Should().Be(145.28m);
        orlen.Close.Should().Be(149.58m);
        orlen.ChangePercent.Should().Be(3.64m);
        orlen.Volume.Should().Be(1_189_780L);
        orlen.Trades.Should().Be(12_518);
        orlen.Traded.Should().BeTrue();
        Math.Round(orlen.ReferencePrice.Value, 2)
            .Should()
            .Be(144.33m, "the change is measured from the previous close, 144.32");
        rows.Single(row => row.Isin == "PLPZU0000011").Volume.Should().Be(968_608L);
        var flat = rows.Single(row => row.Isin == "PLTALEX00017");
        flat.Open.Should().Be(17.30m);
        flat.Close.Should().Be(17.30m);
        flat.Traded.Should().BeTrue("a line can trade at one price all session");
    }

    [Fact]
    public void Read_ANegativeChange_IsSigned()
    {
        var rows = GpwSessionArchiveParser.Read(
            Fixture("archive.2026-10-02.excerpt.html"),
            new DateOnly(2026, 10, 2)
        );

        rows.Single(row => row.Isin == "PLOPTTC00011").ChangePercent.Should().Be(-0.39m);
        rows.Single(row => row.Isin == "PLPKN0000018").Close.Should().Be(144.32m);
    }

    [Fact]
    public void Read_ALineThatDidNotTrade_IsNoBar()
    {
        var rows = GpwSessionArchiveParser.Read(
            Fixture("archive.2020-01-02.excerpt.html"),
            new DateOnly(2020, 1, 2)
        );

        var untraded = rows.Single(row => row.Isin == "PLNFI0600010");
        untraded.Traded.Should().BeFalse();
        untraded.Open.Should().Be(0m);
        untraded.High.Should().Be(0m);
        untraded.Low.Should().Be(0m);
        untraded
            .Close.Should()
            .Be(0.20m, "the close of a line that did not trade is its reference price");
        rows.Single(row => row.Isin == "PLPKN0000018").Close.Should().Be(86.96m);
    }

    [Fact]
    public void Read_ADateWithoutASession_ReadsAsNone() =>
        GpwSessionArchiveParser
            .Read(Fixture("archive.2026-10-04.no-session.excerpt.html"), new DateOnly(2026, 10, 4))
            .Should()
            .BeNull();

    [Fact]
    public void Read_ATruncatedPage_IsRefused()
    {
        var html = Fixture("archive.2026-10-05.excerpt.html");
        var cut = html[..(html.IndexOf("PLPZU0000011", StringComparison.Ordinal) + 200)];

        var read = () => GpwSessionArchiveParser.Read(cut, new DateOnly(2026, 10, 5));

        read.Should().Throw<InvalidDataException>().WithMessage("*truncated*");
    }

    [Fact]
    public void Read_APageOfAnotherDate_IsRefused()
    {
        var read = () =>
            GpwSessionArchiveParser.Read(
                Fixture("archive.2026-10-05.excerpt.html"),
                new DateOnly(2026, 10, 6)
            );

        read.Should().Throw<InvalidDataException>().WithMessage("*another date*");
    }

    [Fact]
    public async Task Fetch_AsksTheDatesArchiveAndHashesThePage()
    {
        var body = File.ReadAllBytes(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "EquityMarkets",
                "Gpw",
                "archive.2026-10-04.no-session.excerpt.html"
            )
        );
        var handler = new DelayedTradeTestHandler([(HttpStatusCode.OK, body, null)]);
        var source = new GpwSessionResultsSource(new HttpClient(handler));

        var page = await source.Fetch(new DateOnly(2026, 10, 4), CancellationToken.None);

        handler
            .Requests.Single()
            .Should()
            .Be(
                new Uri(
                    "https://www.gpw.pl/archiwum-notowan-full?type=10&instrument=&date=04-10-2026"
                )
            );
        page.HasSession.Should().BeFalse();
        page.Rows.Should().BeEmpty();
        page.Bytes.Should().Be(body.Length);
        page.Sha256.Should().HaveLength(64);
    }

    [Fact]
    public void Read_StatesEachLinesShortName()
    {
        var rows = GpwSessionArchiveParser.Read(
            Fixture("archive.2023-11-27.excerpt.html"),
            new DateOnly(2023, 11, 27)
        );

        rows.Select(row => (row.Name, row.Isin))
            .Should()
            .Equal(
                ("11BIT", "PL11BTS00015"),
                ("ALUMETAL", "PLALMTL00023"),
                ("PKNORLEN", "PLPKN0000018")
            );
        var alumetal = rows.Single(row => row.Name == "ALUMETAL");
        alumetal
            .Traded.Should()
            .BeFalse("its last listed session carried its close without a trade");
        alumetal.Close.Should().Be(81.30m);
    }

    [Fact]
    public void Read_ARowWithoutAShortName_KeepsItsFiguresAndStatesNoName()
    {
        var html = Fixture("archive.2023-11-27.excerpt.html")
            .Replace(">ALUMETAL<", $">{new string('A', 33)}<", StringComparison.Ordinal);

        var rows = GpwSessionArchiveParser.Read(html, new DateOnly(2023, 11, 27));

        rows.Should().HaveCount(3, "the bar repair matches a session's rows by ISIN alone");
        var unnamed = rows.Single(row => row.Isin == "PLALMTL00023");
        unnamed.Name.Should().BeNull();
        unnamed.Close.Should().Be(81.30m);
    }

    [Fact]
    public void ReadInstrument_ReadsEverySessionOldestFirst()
    {
        var rows = GpwSessionArchiveParser.ReadInstrument(
            Fixture("archive.instrument.ALUMETAL.excerpt.html"),
            "ALUMETAL"
        );

        rows.Should().HaveCount(32);
        rows.Select(row => row.SessionDate).Should().BeInAscendingOrder();
        rows.Should()
            .OnlyContain(row => row.Result.Isin == "PLALMTL00023" && row.Result.Currency == "PLN");
        var first = rows[0];
        first.SessionDate.Should().Be(new DateOnly(2014, 7, 17));
        first.Result.Name.Should().Be("ALUMETAL");
        first.Result.Open.Should().Be(34.90m);
        first.Result.High.Should().Be(35.29m);
        first.Result.Low.Should().Be(33.99m);
        first.Result.Close.Should().Be(35.10m);
        first.Result.ChangePercent.Should().Be(0.29m);
        first.Result.Volume.Should().Be(115_600L);
        first.Result.Trades.Should().Be(244);
        var exDividend = rows.Single(row => row.SessionDate == new DateOnly(2023, 4, 26));
        exDividend.Result.Close.Should().Be(79.30m);
        exDividend.Result.ChangePercent.Should().Be(4.48m);
        var last = rows[^1];
        last.SessionDate.Should().Be(new DateOnly(2023, 11, 27));
        last.Result.Traded.Should().BeFalse();
        last.Result.Close.Should().Be(81.30m);
    }

    [Fact]
    public void ReadInstrument_AnUnknownName_ReadsAsNoSession()
    {
        var html = Fixture("archive.2026-10-04.no-session.excerpt.html")
            .Replace("(04-10-2026)", "(NOSUCHNAME)", StringComparison.Ordinal);

        GpwSessionArchiveParser.ReadInstrument(html, "NOSUCHNAME").Should().BeEmpty();
    }

    [Fact]
    public void ReadInstrument_APageOfAnotherInstrument_IsRefused()
    {
        var read = () =>
            GpwSessionArchiveParser.ReadInstrument(
                Fixture("archive.instrument.ALUMETAL.excerpt.html"),
                "ALUMETALX"
            );

        read.Should().Throw<InvalidDataException>().WithMessage("*another date or instrument*");
    }

    [Fact]
    public void ReadInstrument_RowsOutOfDateOrder_AreRefused()
    {
        var html = Fixture("archive.instrument.ALUMETAL.excerpt.html")
            .Replace(
                "data-value=\"20140718\">18-07-2014",
                "data-value=\"20140716\">16-07-2014",
                StringComparison.Ordinal
            );

        var read = () => GpwSessionArchiveParser.ReadInstrument(html, "ALUMETAL");

        read.Should().Throw<InvalidDataException>().WithMessage("*date order*");
    }

    [Fact]
    public void ReadInstrument_ATruncatedPage_IsRefused()
    {
        var html = Fixture("archive.instrument.ALUMETAL.excerpt.html");
        var cut = html[..html.IndexOf("20-11-2023", StringComparison.Ordinal)];

        var read = () => GpwSessionArchiveParser.ReadInstrument(cut, "ALUMETAL");

        read.Should().Throw<InvalidDataException>().WithMessage("*truncated*");
    }

    [Fact]
    public async Task FetchHistory_AsksTheInstrumentsArchive()
    {
        var body = File.ReadAllBytes(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "EquityMarkets",
                "Gpw",
                "archive.instrument.ALUMETAL.excerpt.html"
            )
        );
        var handler = new DelayedTradeTestHandler([(HttpStatusCode.OK, body, null)]);
        var source = new GpwSessionResultsSource(new HttpClient(handler));

        var page = await source.FetchHistory("ALUMETAL", CancellationToken.None);

        handler
            .Requests.Single()
            .Should()
            .Be(new Uri("https://www.gpw.pl/archiwum-notowan-full?type=10&instrument=ALUMETAL"));
        page.Rows.Should().HaveCount(32);
        page.SourceUrl.Should().Be(source.HistoryUrl("ALUMETAL"));
        page.Bytes.Should().Be(body.Length);
    }
}
