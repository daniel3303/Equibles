using Equibles.DelayedTrades.BusinessLogic.Prints;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Xetra.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: every row of a real part parses; each Xetra segment binds to XETR; only an unflagged CLOB print on an
/// order-book segment forms a price (auctions and trade-at-close included), while retail fills, midpoint and
/// off-book prints count in volume only; a cancelled or amended row is a modification; a spooled session of
/// concatenated parts reads as one stream.
/// </summary>
public class XetraPostTradeParserTests
{
    private static List<DelayedTradePrint> Read(
        byte[] gzip,
        DelayedTradeParseCounters counters = null
    ) =>
        XetraPostTradeParser
            .Read(
                new MemoryStream(gzip),
                XetraPostTradeParser.MaxInflatedPartBytes,
                counters ?? new DelayedTradeParseCounters()
            )
            .ToList();

    private static List<DelayedTradePrint> Excerpt(params string[] minutes) =>
        minutes
            .SelectMany(minute =>
                Read(XetraFixture.Excerpt($"DETR-posttrade-2026-12-07T{minute}.json.gz"))
            )
            .ToList();

    [Fact]
    public void AWholeRealPart_ParsesEveryRow()
    {
        var counters = new DelayedTradeParseCounters();

        var prints = Read(XetraFixture.Bytes(XetraFixture.WholeMiddayPart), counters);

        counters.Rows.Should().Be(573);
        counters.MalformedRows.Should().Be(0);
        prints.Should().HaveCount(573);
        prints.Should().OnlyContain(print => print.Venue == "XETR");
        prints.Should().OnlyContain(print => print.TradedAtUtc.Kind == DateTimeKind.Utc);
        prints
            .Should()
            .OnlyContain(print =>
                print.PublishedAtUtc >= new DateTime(2026, 12, 7, 11, 0, 0, DateTimeKind.Utc)
                && print.PublishedAtUtc < new DateTime(2026, 12, 7, 11, 1, 0, DateTimeKind.Utc)
            );
    }

    [Fact]
    public void AnEmptyPart_HasNoRow()
    {
        var counters = new DelayedTradeParseCounters();

        Read(XetraFixture.Bytes(XetraFixture.EmptyPart), counters).Should().BeEmpty();
        counters.Rows.Should().Be(0);
    }

    [Fact]
    public void AnOrderBookPrint_FormsThePrice()
    {
        var print = Excerpt("08_00")
            .First(print => print.Isin == "DE0007164600" && print.MarketMechanism == "1");

        print.Venue.Should().Be("XETR");
        print.Currency.Should().Be("EUR");
        print.PriceNotation.Should().Be("MONE");
        DelayedTradePrintFilter.IsPriceForming(print).Should().BeTrue();
    }

    [Fact]
    public void ARetailFill_CountsButNeverFormsThePrice()
    {
        // 07:01:01.124805201Z, an EUNL fill of the retail service an hour before the order book opens; the file
        // states nanoseconds and the 100-nanosecond tick keeps seven digits.
        var print = Excerpt("07_01").First(print => print.Isin == "IE00B4L5Y983");

        print
            .TradedAtUtc.Should()
            .Be(new DateTime(2026, 12, 7, 7, 1, 1, DateTimeKind.Utc).AddTicks(1248052));
        print.Price.Should().Be(129.395m);
        print.Quantity.Should().Be(884m);
        print.MarketMechanism.Should().Be("2");
        DelayedTradePrintFilter.IsCounted(print).Should().BeTrue();
        DelayedTradePrintFilter.IsPriceForming(print).Should().BeFalse();
    }

    [Fact]
    public void AMidpointPrint_IsDarkAndBenchmarked_AndBindsToXetr()
    {
        var print = Excerpt("08_02", "08_03", "08_04", "11_00", "11_01", "11_02")
            .First(print => print.Isin == "DE000A0HL8N9" && print.MarketMechanism == "3");

        print.Venue.Should().Be("XETR");
        print.BenchmarkIndicator.Should().Be("RFPT");
        DelayedTradePrintFilter.IsDark(print).Should().BeTrue();
        DelayedTradePrintFilter.IsPriceForming(print).Should().BeFalse();
        DelayedTradePrintFilter.IsCounted(print).Should().BeTrue();
    }

    [Fact]
    public void ARequestForQuote_IsOffBook_AndNeverFormsThePrice()
    {
        var print = Excerpt("08_27")
            .Single(print => print.Isin == "LU2233156582" && print.Quantity == 5000m);

        print.Venue.Should().Be("XETR");
        print.MarketMechanism.Should().Be("4");
        print.Price.Should().Be(21.885m);
        DelayedTradePrintFilter.IsPriceForming(print).Should().BeFalse();
        DelayedTradePrintFilter.IsCounted(print).Should().BeTrue();
    }

    [Fact]
    public void AZeroQuantityPrint_IsNotCounted()
    {
        var prints = Excerpt("12_13").Where(print => print.Quantity == 0m).ToList();

        prints.Should().NotBeEmpty();
        prints.Should().OnlyContain(print => !DelayedTradePrintFilter.IsCounted(print));
    }

    [Fact]
    public void AnotherCurrencyOfTheSameIsin_KeepsItsCurrency()
    {
        var usd = Excerpt("08_15")
            .Where(print => print.Isin == "CH0454664001" && print.Currency == "USD");

        usd.Should().NotBeEmpty();
        usd.Should().OnlyContain(print => print.Venue == "XETR");
    }

    // The closing auction uncrossed between 16:35:45 and 16:36:00 UTC; the trade-at-close prints after it at the
    // auction's price, on the order book, so the session's last price is the close either way.
    [Fact]
    public void TheClosingAuctionAndTradeAtClose_FormTheSessionsLastPrice()
    {
        var sap = Excerpt(Enumerable.Range(28, 22).Select(minute => $"16_{minute:00}").ToArray())
            .Where(print =>
                print.Isin == "DE0007164600" && DelayedTradePrintFilter.IsPriceForming(print)
            )
            .OrderBy(print => print.TradedAtUtc)
            .ToList();
        var auction = sap.Where(print =>
                print.TradedAtUtc >= new DateTime(2026, 12, 7, 16, 35, 0, DateTimeKind.Utc)
            )
            .ToList();

        auction.Should().NotBeEmpty();
        auction.Select(print => print.Price).Distinct().Should().ContainSingle();
    }

    [Theory]
    [InlineData("XETA", "CLOB", null, "1", true)]
    [InlineData("XETB", "CLOB", "ALGO", "1", true)]
    [InlineData("XETS", "CLOB", null, "1", true)]
    [InlineData("XETA", "RETL", null, "2", false)]
    [InlineData("XEMA", "OTHR", "ALGO,RFPT", "3", false)]
    [InlineData("XETU", "RFQT", "ALGO", "4", false)]
    [InlineData("XETA", "OTHR", null, "7", false)]
    [InlineData("XETA", "CLOB", "RFPT", "1", false)]
    [InlineData("XETA", "CLOB", "NLIQ", "1", false)]
    [InlineData("XETA", "CLOB", "SIZE", "1", false)]
    public void ThePriceFormingRule(
        string segment,
        string tradingSystem,
        string flags,
        string mechanism,
        bool priceForming
    )
    {
        var print = XetraPostTradeParser.ReadRow(
            XetraFixture.Row(
                "SYNTH-1",
                new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc),
                segment: segment,
                tradingSystem: tradingSystem,
                flags: flags
            ),
            1
        );

        print.Venue.Should().Be("XETR");
        print.MarketMechanism.Should().Be(mechanism);
        DelayedTradePrintFilter.IsPriceForming(print).Should().Be(priceForming);
    }

    [Fact]
    public void ASegmentOutsideXetra_KeepsItsOwnCode()
    {
        var print = XetraPostTradeParser.ReadRow(
            XetraFixture.Row(
                "SYNTH-1",
                new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc),
                segment: "XFRA"
            ),
            1
        );

        print.Venue.Should().Be("XFRA");
        DelayedTradePrintFilter.IsPriceForming(print).Should().BeFalse();
    }

    [Theory]
    [InlineData("CANC", DelayedTradeModification.Cancellation)]
    [InlineData("ALGO,CANC", DelayedTradeModification.Cancellation)]
    [InlineData("AMND", DelayedTradeModification.Amendment)]
    [InlineData("ALGO", DelayedTradeModification.None)]
    public void CancelAndAmendFlags_AreModifications(
        string flags,
        DelayedTradeModification expected
    )
    {
        var print = XetraPostTradeParser.ReadRow(
            XetraFixture.Row(
                "SYNTH-1",
                new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc),
                flags: flags
            ),
            1
        );

        print.Modification.Should().Be(expected);
    }

    [Fact]
    public void AMissingPrice_IsKeptAndMarked()
    {
        var print = XetraPostTradeParser.ReadRow(
            XetraFixture.Row(
                "SYNTH-1",
                new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc),
                price: null
            ),
            1
        );

        print.MissingPrice.Should().BeTrue();
        DelayedTradePrintFilter.IsCounted(print).Should().BeFalse();
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("""{"instrumentIdentificationCode":"DE0007164600"}""")]
    [InlineData(
        """{"instrumentIdentificationCode":"DE0007164600","venueOfExecution":"XETA","transactionIdentificationCode":"1","quantity":1,"tradingDateAndTime":"2026-12-07T10:00:00+01:00","publicationDateAndTime":"2026-12-07T10:00:00Z"}"""
    )]
    public void AMalformedRow_IsCountedAndSkipped(string line)
    {
        var counters = new DelayedTradeParseCounters();
        var gzip = XetraFixture.Gzip(
            line
                + "\n"
                + XetraFixture.Row("SYNTH-2", new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc))
        );

        var prints = Read(gzip, counters);

        prints.Should().ContainSingle().Which.TradeId.Should().Be("SYNTH-2");
        counters.Rows.Should().Be(2);
        counters.MalformedRows.Should().Be(1);
    }

    [Fact]
    public void TooManyMalformedRows_MeanTheFileChangedShape()
    {
        var gzip = XetraFixture.Gzip(
            string.Join('\n', Enumerable.Repeat("{}", XetraPostTradeParser.MaxMalformedRows + 1))
        );

        var act = () => Read(gzip);

        act.Should().Throw<InvalidDataException>().WithMessage("*changed shape*");
    }

    // A session spooled whole holds every part's stray rows; they stay strays while the good rows outnumber them.
    [Fact]
    public void StrayMalformedRows_AmongManyGoodOnes_AreSkipped()
    {
        var at = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        var lines = Enumerable
            .Range(0, XetraPostTradeParser.MaxMalformedRows + 1)
            .SelectMany(block =>
                Enumerable
                    .Range(0, 10)
                    .Select(row => XetraFixture.Row($"SYNTH-{block}-{row}", at.AddSeconds(row)))
                    .Append("{}")
            );
        var counters = new DelayedTradeParseCounters();

        var prints = Read(XetraFixture.Gzip(string.Join('\n', lines)), counters);

        prints.Should().HaveCount(10 * (XetraPostTradeParser.MaxMalformedRows + 1));
        counters.MalformedRows.Should().Be(XetraPostTradeParser.MaxMalformedRows + 1);
    }

    [Fact]
    public void ConcatenatedParts_ReadAsOneSession()
    {
        var names = XetraFixture.ExcerptNames();
        var expected = names.Sum(name => Read(XetraFixture.Excerpt(name)).Count);
        var spool = names.SelectMany(XetraFixture.Excerpt).ToArray();

        var prints = Read(spool);

        prints.Should().HaveCount(expected);
        prints.Should().HaveCount(724);
    }

    [Fact]
    public void AnInflatedPartPastTheCap_IsRefused()
    {
        var gzip = XetraFixture.Bytes(XetraFixture.WholeMiddayPart);

        var act = () =>
            XetraPostTradeParser
                .Read(new MemoryStream(gzip), 1024, new DelayedTradeParseCounters())
                .ToList();

        act.Should().Throw<InvalidDataException>().WithMessage("*cap*");
    }
}
