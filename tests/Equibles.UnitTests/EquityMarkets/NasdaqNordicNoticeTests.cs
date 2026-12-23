using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.UnitTests.EquityMarkets;

public class NasdaqNordicNoticeTests
{
    private const string Helsinki = "notice.move-to-first-north.HEL.html";
    private const string Stockholm = "notice.move-to-first-north.STO.html";
    private const string Copenhagen = "notice.removal.CPH.html";
    private const string Search = "notice-search.STO.main-market.json";

    private static string Fixture(string name) =>
        File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "EquityMarkets",
                "NasdaqNordic",
                name
            )
        );

    private static NasdaqNordicNoticeEvent Read(string html) =>
        NasdaqNordicNoticeReader
            .Read(NasdaqNordicNoticeParser.ReadPage(html))
            .Should()
            .ContainSingle()
            .Subject;

    // A notice in the recorded pages' shape around the text a test states.
    private static NasdaqNordicNoticeEvent ReadText(
        string text,
        string category = "First North Growth Market - Equities",
        string headline = "Notice",
        string publisher = "Nasdaq Stockholm AB"
    ) =>
        NasdaqNordicNoticeReader
            .Read(
                new NasdaqNordicNoticePage
                {
                    DisclosureId = "1",
                    Source = $"{publisher} - {category}",
                    Headline = headline,
                    PublishedAt = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc),
                    Text = text,
                }
            )
            .Should()
            .ContainSingle()
            .Subject;

    // Stockholm's search answers for the whole group, Iceland's notices included.
    [Fact]
    public void Search_ReadsEveryItemAndTellsTheShareNoticesOfOurExchangesApart()
    {
        var reply = NasdaqNordicNoticeParser.ReadSearch(Fixture(Search));

        (reply.Items.Count, reply.Unreadable).Should().Be((20, 0));
        reply
            .Items.Where(item => !item.IsEquityNotice)
            .Should()
            .HaveCount(3)
            .And.OnlyContain(item => item.Publisher == "NASDAQ Iceland hf.");
    }

    [Fact]
    public void Search_GivesEachItemItsTimeInUtcAndTheAddressOfItsEnglishPage()
    {
        var items = NasdaqNordicNoticeParser.ReadSearch(Fixture(Search)).Items;

        var fastator = items[0];
        fastator.PublishedAt.Should().Be(new DateTime(2026, 12, 22, 14, 9, 3, DateTimeKind.Utc));
        fastator.PublishedAt.Kind.Should().Be(DateTimeKind.Utc);
        fastator
            .Address.ToString()
            .Should()
            .Be("https://view.news.eu.nasdaq.com/view?id=1484562&lang=en");
        items.Should().OnlyContain(item => item.Address.Language == "en");
    }

    [Fact]
    public void Search_CountsAnItemThatNamesNoNoticeAndKeepsTheOthers()
    {
        var reply = NasdaqNordicNoticeParser.ReadSearch(
            Fixture(Search).Replace("\"disclosureId\" : 1484562,", "")
        );

        (reply.Items.Count, reply.Unreadable).Should().Be((19, 1));
    }

    [Theory]
    [InlineData("<html><body>Service unavailable</body></html>")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"results":{"item":[]},"count":0}""")]
    [InlineData("""{"results":{"item":[{"id":1}]},"count":1}""")]
    public void Search_RefusesAnythingElse(string document)
    {
        var read = () => NasdaqNordicNoticeParser.ReadSearch(document);

        read.Should().Throw<InvalidDataException>();
    }

    // Past its last notice the search still counts them all.
    [Fact]
    public void Search_ReadsAPagePastItsLastNotice()
    {
        NasdaqNordicNoticeParser
            .ReadSearch("""{"results":{"item":[]},"count":3}""")
            .Items.Should()
            .BeEmpty();
    }

    [Fact]
    public void Page_RefusesAnErrorPageSoItIsAskedForAgain()
    {
        var read = () =>
            NasdaqNordicNoticeParser.ReadPage("<html><body>Service unavailable</body></html>");

        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Helsinki_StatesAMoveInParagraphsWithoutACurrency()
    {
        var page = NasdaqNordicNoticeParser.ReadPage(Fixture(Helsinki));
        var stated = Read(Fixture(Helsinki));

        page.DisclosureId.Should().Be("1484504");
        page.PublishedAt.Should().Be(new DateTime(2026, 12, 22, 9, 44, 18, DateTimeKind.Utc));
        stated
            .Should()
            .BeEquivalentTo(
                new NasdaqNordicNoticeEvent
                {
                    Kind = NasdaqNordicNoticeKind.Move,
                    StatedIsins = ["FI4000349113"],
                    Market = NasdaqNordicMarket.Helsinki,
                    Isin = "FI4000349113",
                    Symbol = "OVARO",
                    OrderBookId = "97068",
                    MarketIdentifierCode = "FSME",
                    FromBoard = NasdaqNordicCategory.MainMarket,
                    LastTradingDay = new DateOnly(2026, 12, 22),
                    ToBoard = NasdaqNordicCategory.FirstNorth,
                    FirstTradingDay = new DateOnly(2026, 12, 23),
                }
            );
    }

    [Fact]
    public void Stockholm_StatesAConditionalMoveInATable()
    {
        var stated = Read(Fixture(Stockholm));

        stated
            .Should()
            .BeEquivalentTo(
                new NasdaqNordicNoticeEvent
                {
                    Kind = NasdaqNordicNoticeKind.Move,
                    StatedIsins = ["SE0015407382"],
                    Market = NasdaqNordicMarket.Stockholm,
                    Isin = "SE0015407382",
                    Symbol = "FASTAT",
                    OrderBookId = "87683",
                    MarketIdentifierCode = "SSME",
                    TradingCurrency = "SEK",
                    FromBoard = NasdaqNordicCategory.MainMarket,
                    LastTradingDay = new DateOnly(2026, 12, 29),
                    ToBoard = NasdaqNordicCategory.FirstNorth,
                    FirstTradingDay = new DateOnly(2026, 12, 30),
                    Conditional = true,
                }
            );
    }

    [Fact]
    public void Copenhagen_StatesARemovalWithoutAVenueCode()
    {
        var stated = Read(Fixture(Copenhagen));

        stated
            .Should()
            .BeEquivalentTo(
                new NasdaqNordicNoticeEvent
                {
                    Kind = NasdaqNordicNoticeKind.Removal,
                    StatedIsins = ["DK0061536828"],
                    Market = NasdaqNordicMarket.Copenhagen,
                    Isin = "DK0061536828",
                    Symbol = "IMPERO",
                    OrderBookId = "220761",
                    FromBoard = NasdaqNordicCategory.FirstNorth,
                    LastTradingDay = new DateOnly(2026, 12, 23),
                }
            );
    }

    [Fact]
    public void Stockholm_AdmitsWithoutAVenueCodeWhereTheStatementNamesTheBoard()
    {
        Read(Fixture("notice.admission.STO.html"))
            .Should()
            .BeEquivalentTo(
                new NasdaqNordicNoticeEvent
                {
                    Kind = NasdaqNordicNoticeKind.Admission,
                    StatedIsins = ["LV0000113751"],
                    Market = NasdaqNordicMarket.Stockholm,
                    Isin = "LV0000113751",
                    Symbol = "INDEXO",
                    OrderBookId = "573645",
                    TradingCurrency = "EUR",
                    ToBoard = NasdaqNordicCategory.FirstNorth,
                    FirstTradingDay = new DateOnly(2026, 12, 21),
                }
            );
    }

    [Fact]
    public void Helsinki_AdmitsWithoutACurrency()
    {
        Read(Fixture("notice.admission.HEL.html"))
            .Should()
            .BeEquivalentTo(
                new NasdaqNordicNoticeEvent
                {
                    Kind = NasdaqNordicNoticeKind.Admission,
                    StatedIsins = ["FI4000620141"],
                    Market = NasdaqNordicMarket.Helsinki,
                    Isin = "FI4000620141",
                    Symbol = "RAINMKR",
                    OrderBookId = "581317",
                    MarketIdentifierCode = "FSME",
                    ToBoard = NasdaqNordicCategory.FirstNorth,
                    FirstTradingDay = new DateOnly(2026, 12, 22),
                }
            );
    }

    [Fact]
    public void AnAdmissionOfTwoClasses_StatesEachInItsOwnColumn()
    {
        var stated = NasdaqNordicNoticeReader.Read(
            NasdaqNordicNoticeParser.ReadPage(Fixture("notice.admission-two-classes.STO.html"))
        );

        stated
            .Select(share => (share.Kind, share.Isin, share.Symbol, share.OrderBookId))
            .Should()
            .Equal(
                (NasdaqNordicNoticeKind.Admission, "SE0030336236", "SKFVER A", "573646"),
                (NasdaqNordicNoticeKind.Admission, "SE0030336244", "SKFVER B", "573647")
            );
        stated
            .Should()
            .OnlyContain(share =>
                share.ToBoard == NasdaqNordicCategory.MainMarket
                && share.FirstTradingDay == new DateOnly(2026, 12, 1)
                && share.MarketIdentifierCode == "XSTO"
                && share.SegmentCurrency == "SEK"
                && share.TradingCurrency == null
                && share.StatedIsins.Count == 2
                && !share.Conditional
            );
    }

    // Stockholm names First North without its country, Helsinki files a main-market delisting under its own category, and a
    // bankruptcy ends the trading on the day of the notice, the equity rights' with it.
    [Theory]
    [InlineData(
        "notice.removal.STO.html",
        "stockholm",
        "SE0010442418",
        "BAHN B",
        NasdaqNordicCategory.FirstNorth,
        "2026-12-30"
    )]
    [InlineData(
        "notice.removal.HEL.html",
        "helsinki",
        "FI0009008098",
        "DOV1V",
        NasdaqNordicCategory.MainMarket,
        "2026-12-15"
    )]
    [InlineData(
        "notice.removal-with-rights.STO.html",
        "stockholm",
        "SE0008216303",
        "CLEMO",
        NasdaqNordicCategory.FirstNorth,
        "2026-12-03"
    )]
    public void ARemoval_NamesTheShareItsBoardAndItsLastDay(
        string file,
        string market,
        string isin,
        string symbol,
        NasdaqNordicCategory board,
        string lastDay
    )
    {
        var stated = Read(Fixture(file));

        (stated.Kind, stated.Market?.Slug, stated.Isin, stated.Symbol, stated.FromBoard)
            .Should()
            .Be((NasdaqNordicNoticeKind.Removal, market, isin, symbol, board));
        (stated.LastTradingDay, stated.ToBoard, stated.Conditional)
            .Should()
            .Be((DateOnly.Parse(lastDay), null, false));
    }

    // The two halves of one move, each published by the board it speaks for.
    [Theory]
    [InlineData("notice.move-from-main-market.HEL.html", "OVARO", "2026-12-22", "2026-12-23")]
    [InlineData("notice.move-to-main-market.CPH.html", "DONKEY", "2026-12-15", "2026-12-16")]
    [InlineData("notice.move-to-main-market-admission.CPH.html", "DONKEY", null, "2026-12-16")]
    public void AMove_IsReadFromEitherOfItsNotices(
        string file,
        string symbol,
        string lastDay,
        string firstDay
    )
    {
        var stated = Read(Fixture(file));
        var down = symbol == "OVARO";

        (stated.Kind, stated.Symbol, stated.LastTradingDay, stated.FirstTradingDay)
            .Should()
            .Be(
                (
                    NasdaqNordicNoticeKind.Move,
                    symbol,
                    lastDay == null ? null : DateOnly.Parse(lastDay),
                    DateOnly.Parse(firstDay)
                )
            );
        (stated.FromBoard, stated.ToBoard)
            .Should()
            .Be(
                down
                    ? (NasdaqNordicCategory.MainMarket, NasdaqNordicCategory.FirstNorth)
                    : (NasdaqNordicCategory.FirstNorth, NasdaqNordicCategory.MainMarket)
            );
    }

    [Theory]
    [InlineData(
        "notice.symbol-change.STO.html",
        "SE0016798417",
        "NETEL",
        "NINFRA",
        NasdaqNordicCategory.MainMarket,
        "2026-12-08"
    )]
    [InlineData(
        "notice.symbol-change-correction.STO.html",
        "SE0016798417",
        "NETEL",
        "NINFRA",
        NasdaqNordicCategory.MainMarket,
        "2026-12-09"
    )]
    [InlineData(
        "notice.symbol-change-first-north.STO.html",
        "SE0005624756",
        "DOXA",
        "NORDVI",
        NasdaqNordicCategory.FirstNorth,
        "2026-11-11"
    )]
    public void AChangeOfSymbol_StatesBothOnTheBoardItIsFiledUnder(
        string file,
        string isin,
        string former,
        string symbol,
        NasdaqNordicCategory board,
        string day
    )
    {
        Read(Fixture(file))
            .Should()
            .BeEquivalentTo(
                new NasdaqNordicNoticeEvent
                {
                    Kind = NasdaqNordicNoticeKind.SymbolChange,
                    StatedIsins = [isin],
                    Market = NasdaqNordicMarket.Stockholm,
                    Isin = isin,
                    Symbol = symbol,
                    FormerSymbol = former,
                    ToBoard = board,
                    FirstTradingDay = DateOnly.Parse(day),
                }
            );
    }

    // Stockholm's reverse splits keep the symbol, Helsinki states no symbol at all, and one notice changes both.
    [Theory]
    [InlineData(
        "notice.isin-change.STO.html",
        "SE0024173637",
        "SE0031315098",
        "ATORX",
        "ATORX",
        "2026-12-08"
    )]
    [InlineData(
        "notice.isin-change.HEL.html",
        "FI0009005987",
        "FI4000603337",
        null,
        null,
        "2026-11-01"
    )]
    [InlineData(
        "notice.isin-and-symbol-change.STO.html",
        "SE0022243812",
        "SE0029856053",
        "SVEAF",
        "SVEAF B",
        "2026-09-18"
    )]
    public void AChangeOfIsin_StatesBothAndTheDay(
        string file,
        string former,
        string isin,
        string formerSymbol,
        string symbol,
        string day
    )
    {
        var stated = Read(Fixture(file));

        (stated.Kind, stated.FormerIsin, stated.Isin, stated.FormerSymbol, stated.Symbol)
            .Should()
            .Be((NasdaqNordicNoticeKind.IsinChange, former, isin, formerSymbol, symbol));
        (stated.ToBoard, stated.FirstTradingDay)
            .Should()
            .Be((NasdaqNordicCategory.MainMarket, DateOnly.Parse(day)));
        stated.StatedIsins.Should().BeEquivalentTo(former, isin);
    }

    // Only one of the two facts a change needs is taken away or altered.
    [Theory]
    [InlineData(
        "notice.symbol-change.STO.html",
        "Old symbol: NETEL",
        "",
        "its symbols do not match the change it states"
    )]
    [InlineData(
        "notice.isin-change.HEL.html",
        "Old ISIN code: FI0009005987",
        "",
        "its ISINs do not match the change it states"
    )]
    [InlineData(
        "notice.isin-change.STO.html",
        "effect from Dec 8, 2026",
        "effect from Dec 9, 2026",
        "it states several changes or days"
    )]
    [InlineData(
        "notice.symbol-change.STO.html",
        "will change issuer name/symbol",
        "will change issuer name/symbol/currency",
        "it states a change that is not recorded"
    )]
    public void AChangeShortOfOneRecordedFact_IsUnrecognised(
        string file,
        string recorded,
        string changed,
        string reason
    )
    {
        var html = Fixture(file);
        html.Should().Contain(recorded);

        var stated = Read(html.Replace(recorded, changed));

        (stated.Kind, stated.Reason).Should().Be((NasdaqNordicNoticeKind.Unrecognised, reason));
    }

    // Recorded notices that leave every line as it is, and one whose foreign share is only quoted here.
    [Theory]
    [InlineData("notice.observation-status.STO.html", "SE0030690368")]
    [InlineData("notice.share-count.HEL.html", "FI4000592506")]
    [InlineData("notice.trading-list.STO.html", "NO0010715394")]
    public void ANoticeThatLeavesTheLineAsItIs_IsUnrelated(string file, string isin)
    {
        var stated = Read(Fixture(file));

        stated.Kind.Should().Be(NasdaqNordicNoticeKind.Unrelated);
        stated.StatedIsins.Should().Equal(isin);
    }

    [Theory]
    [InlineData("Lift of Suspension in Fastator at XSTO")]
    [InlineData("Change of certified adviser for Fastator")]
    [InlineData("Change of ICB for Fastator")]
    [InlineData("Changes to the Market Cap Segments")]
    [InlineData("Listing of subscription rights and paid subscription shares of Fastator")]
    public void AHeadlineOfARoutineNotice_IsUnrelated(string headline)
    {
        ReadText("ISIN: SE0015407382\nShort name: FASTAT", headline: headline)
            .Kind.Should()
            .Be(NasdaqNordicNoticeKind.Unrelated);
    }

    // Under the same headline, words that can undo an earlier notice are never passed over.
    [Fact]
    public void ARoutineHeadlineOverAReversal_IsUnrecognised()
    {
        var stated = ReadText(
            "The company has withdrawn its application for delisting and its observation status is removed.\nISIN: SE0015407382\nShort name: FASTAT",
            headline: "Fastator observation status removed"
        );

        (stated.Kind, stated.Reason)
            .Should()
            .Be((NasdaqNordicNoticeKind.Unrecognised, "it can take back an earlier notice"));
    }

    [Theory]
    [InlineData("Nasdaq Stockholm AB", "stockholm")]
    [InlineData("Nasdaq Helsinki Ltd", "helsinki")]
    [InlineData("First North Denmark", "copenhagen")]
    [InlineData("NASDAQ Iceland hf.", null)]
    public void FirstNorthWithoutItsCountry_IsThePublishersOwn(string publisher, string market)
    {
        var stated = ReadText(
            "The last day of trading on Nasdaq First North Growth Market will be December 30, 2026.\nISIN code: SE0010442418\nShort name: BAHN B",
            publisher: publisher
        );

        stated.Market?.Slug.Should().Be(market);
        stated
            .Kind.Should()
            .Be(
                market == null
                    ? NasdaqNordicNoticeKind.Unrecognised
                    : NasdaqNordicNoticeKind.Removal
            );
    }

    // Each case takes one fact away from a recorded page, or changes one word of its statement.
    [Theory]
    [InlineData(Stockholm, "SE0015407382", "SE0015407383", "it states no valid ISIN")]
    [InlineData(Helsinki, "ISIN code:", "", "it states no valid ISIN")]
    [InlineData(Helsinki, "Trading code: OVARO", "", "it states no short name or trading code")]
    [InlineData(
        Stockholm,
        "SSME",
        "FNSE extra",
        "it states no market identifier code of its board"
    )]
    [InlineData(Stockholm, "SSME", "FSME", "it states no market identifier code of its board")]
    [InlineData(
        Stockholm,
        "December 30, 2026",
        "a later day",
        "it speaks of an admission in words that are not recorded"
    )]
    [InlineData(
        Helsinki,
        "will be 22 December 2026",
        "will be 2026-12-22",
        "it speaks of a removal in words that are not recorded"
    )]
    [InlineData(
        Stockholm,
        "December 30, 2026",
        "December 28, 2026",
        "its first day comes before the last one it states"
    )]
    [InlineData(
        Stockholm,
        "last day of trading on Nasdaq Stockholm",
        "last day of trading on Nasdaq Helsinki",
        "its boards are not the two of one exchange"
    )]
    [InlineData(
        Copenhagen,
        "Reference is made",
        "The paid subscription shares end too. Reference is made",
        "it speaks of rights or temporary shares"
    )]
    [InlineData(
        Copenhagen,
        "Reference is made",
        "Its other share is DK0010244508. Reference is made",
        "it names several securities"
    )]
    public void ANoticeShortOfOneRecordedFact_IsUnrecognised(
        string file,
        string recorded,
        string changed,
        string reason
    )
    {
        var html = Fixture(file);
        html.Should().Contain(recorded);

        var stated = Read(html.Replace(recorded, changed));

        (stated.Kind, stated.Reason).Should().Be((NasdaqNordicNoticeKind.Unrecognised, reason));
    }

    [Fact]
    public void AnUnrecognisedNotice_StillNamesItsShare()
    {
        var stated = Read(Fixture(Stockholm).Replace("December 30, 2026", "a later day"));

        stated.StatedIsins.Should().Equal("SE0015407382");
    }

    [Theory]
    [InlineData("The trading code of the share is changed.\nISIN: SE0015407382\nShort name: NEW")]
    [InlineData("A decision on the shares will follow.\nISIN: SE0015407382\nShort name: FASTAT")]
    public void ANoticeOfAnotherKind_IsUnrecognised(string text)
    {
        ReadText(text).Kind.Should().Be(NasdaqNordicNoticeKind.Unrecognised);
    }

    [Theory]
    [InlineData("23 December 2026")]
    [InlineData("December 23, 2026")]
    public void AnAdmissionWithoutADeparture_IsReadInBothDateOrders(string day)
    {
        var stated = ReadText(
            $"Nasdaq Helsinki Ltd has admitted the company's shares to trading on Nasdaq First North Growth Market Finland with effect from {day}.\nTrading code: OVARO\nISIN code: FI4000349113\nMIC code: FSME"
        );

        (stated.Kind, stated.ToBoard, stated.FirstTradingDay, stated.FromBoard)
            .Should()
            .Be(
                (
                    NasdaqNordicNoticeKind.Admission,
                    NasdaqNordicCategory.FirstNorth,
                    new DateOnly(2026, 12, 23),
                    null
                )
            );
    }

    [Theory]
    [InlineData("https://view.news.eu.nasdaq.com/view?id=b1&lang=en&src=rss", "b1")]
    [InlineData(" https://view.news.eu.nasdaq.com/view?lang=en&id=b1 ", "b1")]
    [InlineData("http://view.news.eu.nasdaq.com/view?id=b1&lang=en", null)]
    [InlineData("https://view.news.eu.nasdaq.com.example.com/view?id=b1&lang=en", null)]
    [InlineData("https://user@view.news.eu.nasdaq.com/view?id=b1&lang=en", null)]
    [InlineData("https://view.news.eu.nasdaq.com/other?id=b1&lang=en", null)]
    [InlineData("https://view.news.eu.nasdaq.com/view?id=b1&id=b2&lang=en", null)]
    [InlineData("https://view.news.eu.nasdaq.com/view?id=b1", null)]
    [InlineData(null, null)]
    public void Address_IsOnlyANoticeOnThePublishersOwnHost(string address, string id)
    {
        NasdaqNordicNoticeAddress.TryParse(address)?.Id.Should().Be(id);
        (NasdaqNordicNoticeAddress.TryParse(address) == null).Should().Be(id == null);
    }
}
