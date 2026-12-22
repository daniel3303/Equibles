using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.HostedService;
using Equibles.EquityMarkets.HostedService.Services.NordicNotices;
using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.UnitTests.EquityMarkets;

public class NordicNoticeTimelineTests
{
    private const string Isin = "SE0015407382";
    private static readonly NasdaqNordicMarket Nasdaq = NasdaqNordicMarket.Stockholm;
    private static readonly EquityMarket Market = NordicNoticeApplier.Market(Nasdaq);
    private static readonly DateTime LastList = Utc(12, 16, 9);

    private static DateTime Utc(int month, int day, int hour = 0) =>
        new(2026, month, day, hour, 0, 0, DateTimeKind.Utc);

    private static NordicStoredNotice Notice(
        string id,
        DateTime publishedAt,
        NasdaqNordicNoticeEvent stated,
        string language = "en"
    ) =>
        new(
            NasdaqNordicNoticeAddress.TryParse(
                $"https://view.news.eu.nasdaq.com/view?id={id}&lang={language}"
            ),
            publishedAt,
            stated
        );

    private static NasdaqNordicNoticeEvent Move(int lastDay, bool toFirstNorth = true) =>
        new()
        {
            Kind = NasdaqNordicNoticeKind.Move,
            Market = Nasdaq,
            Isin = Isin,
            StatedIsins = [Isin],
            Symbol = "FASTAT",
            FromBoard = toFirstNorth
                ? NasdaqNordicCategory.MainMarket
                : NasdaqNordicCategory.FirstNorth,
            LastTradingDay = new DateOnly(2026, 12, lastDay),
            ToBoard = toFirstNorth
                ? NasdaqNordicCategory.FirstNorth
                : NasdaqNordicCategory.MainMarket,
            FirstTradingDay = new DateOnly(2026, 12, lastDay + 1),
        };

    private static NasdaqNordicNoticeEvent Unread(string isin = Isin) =>
        new() { Reason = "it states no admission or removal", StatedIsins = [isin] };

    private static List<NordicNoticeClaim> Standing(params NordicStoredNotice[] notices) =>
        NordicNoticeTimeline.Standing(Market, Nasdaq, notices, LastList);

    [Theory]
    [InlineData("nasdaq-stockholm", "2026-12-30", "2026-12-29T23:00:00Z")]
    [InlineData("nasdaq-copenhagen", "2026-12-24", "2026-12-23T23:00:00Z")]
    [InlineData("nasdaq-helsinki", "2026-12-23", "2026-12-22T22:00:00Z")]
    [InlineData("nasdaq-helsinki", "2026-07-01", "2026-06-30T21:00:00Z")]
    public void Midnight_IsTheMarketsOwn(string code, string day, string utc)
    {
        NordicNoticeTimeline
            .Midnight(EquityMarketCatalog.TryGet(code), DateOnly.Parse(day))
            .Should()
            .Be(DateTimeOffset.Parse(utc).UtcDateTime);
    }

    [Fact]
    public void OneNoticeUnderTwoIds_IsOneMove()
    {
        var standing = Standing(
            Notice("b1", Utc(12, 22, 14), Move(29)),
            Notice("b2", Utc(12, 22, 15), Move(29))
        );

        standing
            .Select(claim => (claim.Notice.Address.Id, claim.Board, claim.Arrives))
            .Should()
            .BeEquivalentTo([
                ("b2", NasdaqNordicCategory.FirstNorth, true),
                ("b2", NasdaqNordicCategory.MainMarket, false),
            ]);
        NordicNoticeTimeline.Due(standing, Utc(12, 29, 22)).Should().BeEmpty();
        NordicNoticeTimeline
            .Due(standing, Utc(12, 29, 23))
            .Select(claim => claim.Arrives)
            .Should()
            .Equal(true, false);
    }

    [Fact]
    public void AnEventTheLastListAlreadyGoverns_IsLeftOut()
    {
        Standing(Notice("b1", Utc(12, 10), Move(14))).Should().BeEmpty();
    }

    // The list was read after the first notice's day, so only the newer day may count.
    [Fact]
    public void APostponedMove_FollowsItsNewestDay()
    {
        var standing = Standing(
            Notice("b1", Utc(12, 14), Move(17)),
            Notice("b2", Utc(12, 17), Move(27))
        );

        standing.Should().HaveCount(2).And.OnlyContain(claim => claim.Notice.Address.Id == "b2");
        NordicNoticeTimeline.Due(standing, Utc(12, 20)).Should().BeEmpty();
    }

    [Fact]
    public void AShareThatCameAndLeftAgain_IsNotBroughtBack()
    {
        var standing = Standing(
            Notice("b1", Utc(12, 15), Move(17)),
            Notice("b2", Utc(12, 18), Move(21, toFirstNorth: false))
        );

        NordicNoticeTimeline
            .Due(standing, Utc(12, 23))
            .Select(claim => (claim.Notice.Address.Id, claim.Board, claim.Arrives))
            .Should()
            .Equal(
                ("b2", NasdaqNordicCategory.MainMarket, true),
                ("b2", NasdaqNordicCategory.FirstNorth, false)
            );
    }

    [Fact]
    public void ALaterNoticeThatWasNotUnderstood_HoldsTheEarlierMove()
    {
        Standing(Notice("b1", Utc(12, 22, 14), Move(29)), Notice("b2", Utc(12, 23), Unread()))
            .Should()
            .HaveCount(2)
            .And.OnlyContain(claim =>
                claim.Held.EndsWith(
                    "id=b2&lang=en was not understood: it states no admission or removal"
                )
            );
    }

    [Fact]
    public void ANoticeThatIsEarlierOrOfAnotherShareOrInAnotherLanguage_HoldsNothing()
    {
        Standing(
                Notice("b1", Utc(12, 22, 14), Move(29)),
                Notice("b0", Utc(12, 21), Unread()),
                Notice("b2", Utc(12, 23), Unread("DK0061536828")),
                Notice("b1", Utc(12, 23), Unread(), "sv")
            )
            .Should()
            .HaveCount(2)
            .And.OnlyContain(claim => claim.Held == null);
    }

    [Fact]
    public async Task PassGate_KeepsTheTwoPassesOfOneMarketApart()
    {
        var gate = new EquityMarketPassGate();

        var held = await gate.Enter("nasdaq-stockholm", CancellationToken.None);

        gate.TryEnter("nasdaq-stockholm").Should().BeNull();
        using (var other = gate.TryEnter("nasdaq-helsinki"))
            other.Should().NotBeNull();
        held.Dispose();
        held.Dispose();
        using var turn = gate.TryEnter("nasdaq-stockholm");
        turn.Should().NotBeNull();
        gate.TryEnter("nasdaq-stockholm").Should().BeNull("a second release frees nothing");
    }
}
