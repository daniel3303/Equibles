using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.UnitTests.EquityMarkets;

public class NasdaqNordicNoticeTests
{
    private const string Helsinki = "notice.move-to-first-north.HEL.html";
    private const string Stockholm = "notice.move-to-first-north.STO.html";
    private const string Copenhagen = "notice.removal.CPH.html";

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
        NasdaqNordicNoticeReader.Read(NasdaqNordicNoticeParser.ReadPage(html));

    // A notice in the recorded pages' shape around the text a test states.
    private static NasdaqNordicNoticeEvent ReadText(
        string text,
        string category = "First North Growth Market - Equities"
    ) =>
        NasdaqNordicNoticeReader.Read(
            new NasdaqNordicNoticePage
            {
                DisclosureId = "1",
                Source = "Nasdaq Stockholm AB - " + category,
                Headline = "Notice",
                Text = text,
            }
        );

    [Theory]
    [InlineData("rss.mainMarketNotices.xml", "Equity Market information")]
    [InlineData("rss.firstNorthNotices.xml", "First North Growth Market - Equities")]
    public void Feed_ReadsEveryItemAndTellsTheShareNoticesOfOurExchangesApart(
        string file,
        string category
    )
    {
        var reply = NasdaqNordicNoticeParser.ReadFeed(Fixture(file));

        (reply.Items.Count, reply.Unreadable).Should().Be((20, 0));
        var shares = reply.Items.Where(item => item.IsEquityNotice).ToList();
        shares.Should().HaveCount(5).And.OnlyContain(item => item.Category == category);
        shares
            .Should()
            .Contain(item =>
                item.Title
                == "Listing of Aktiebolaget Fastator (publ) on Nasdaq First North Growth Market and delisting from Nasdaq Stockholm"
            );
    }

    [Fact]
    public void Feed_GivesEachItemItsTimeAndAnAddressWithoutTheTrackingParameter()
    {
        var impero = NasdaqNordicNoticeParser
            .ReadFeed(Fixture("rss.firstNorthNotices.xml"))
            .Items.Single(item => item.Title == "Impero A/S - Removal from trading");

        impero.PublishedAt.Should().Be(new DateTime(2026, 12, 22, 11, 37, 28, DateTimeKind.Utc));
        impero
            .Address.ToString()
            .Should()
            .Be(
                "https://view.news.eu.nasdaq.com/view?id=bef400fd3a74370622d2c1a78fecfaed8&lang=en"
            );
    }

    [Fact]
    public void Feed_CountsAnItemThatNamesNoNoticeAndKeepsTheOthers()
    {
        var feed = Fixture("rss.firstNorthNotices.xml")
            .Replace(
                "view?id=bef400fd3a74370622d2c1a78fecfaed8",
                "elsewhere?id=bef400fd3a74370622d2c1a78fecfaed8"
            );

        var reply = NasdaqNordicNoticeParser.ReadFeed(feed);

        (reply.Items.Count, reply.Unreadable).Should().Be((19, 1));
    }

    [Theory]
    [InlineData("<html><body>Service unavailable</body></html>")]
    [InlineData("<rss><channel></channel></rss>")]
    [InlineData("not a feed")]
    [InlineData("<!DOCTYPE rss [<!ENTITY a \"b\">]><rss><channel><item/></channel></rss>")]
    public void Feed_RefusesAnythingElse(string document)
    {
        var read = () => NasdaqNordicNoticeParser.ReadFeed(document);

        read.Should().Throw<InvalidDataException>();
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
        var stated = NasdaqNordicNoticeReader.Read(page);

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
    [InlineData("The shares are given observation status.\nISIN: SE0015407382\nShort name: FASTAT")]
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
