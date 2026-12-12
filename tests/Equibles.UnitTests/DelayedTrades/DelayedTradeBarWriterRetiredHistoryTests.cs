using Equibles.CommonStocks.Data.Models;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Gpw.SessionResults;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: a retired line's archive is written as the venue-owned series of a withdrawn, verified, delisted line:
/// traded sessions only, none after DelistedOn, and a rerun of the same page changes nothing. A line that is live,
/// unverified or quoted in another currency is refused whole.
/// </summary>
public class DelayedTradeBarWriterRetiredHistoryTests
{
    private static readonly DateOnly LocalToday = new(2026, 12, 11);

    private static List<InstrumentSessionRow> Alumetal() =>
        GpwSessionArchiveParser.ReadInstrument(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "EquityMarkets",
                    "Gpw",
                    "archive.instrument.ALUMETAL.excerpt.html"
                )
            ),
            "ALUMETAL"
        );

    private static DelayedTradeBarWriter Writer(DelayedTradeDbFixture db) =>
        new(db.ScopeFactory, NullLogger<DelayedTradeBarWriter>.Instance);

    [Fact]
    public async Task ADelistedLine_TakesItsTradedSessions_AndARerunChangesNothing()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = RetiredLineServiceTests.SeedRetired(
            db,
            "ALUMETAL",
            new DateOnly(2023, 11, 27)
        );
        var writer = Writer(db);

        var first = await writer.WriteRetiredHistory(
            db.Reference(issuer),
            Alumetal(),
            LocalToday,
            CancellationToken.None
        );
        var again = await writer.WriteRetiredHistory(
            db.Reference(issuer),
            Alumetal(),
            LocalToday,
            CancellationToken.None
        );

        first.Should().Be(new RetiredHistoryWrite(20, 0, 0, 0, 2, false, false));
        again.Should().Be(new RetiredHistoryWrite(0, 0, 20, 0, 2, false, false));
        db.Prices(db.ListingOf(issuer).Id).Should().HaveCount(20);
    }

    [Fact]
    public async Task NoSessionAfterTheDelisting_IsWritten()
    {
        var db = new DelayedTradeDbFixture();
        var delistedOn = new DateOnly(2023, 4, 26);
        var issuer = RetiredLineServiceTests.SeedRetired(db, "ALUMETAL", delistedOn);

        var written = await Writer(db)
            .WriteRetiredHistory(
                db.Reference(issuer),
                Alumetal(),
                LocalToday,
                CancellationToken.None
            );

        var prices = db.Prices(db.ListingOf(issuer).Id);
        prices.Should().OnlyContain(price => price.Date <= delistedOn);
        prices.Should().HaveCount(10);
        written.SkippedInvalid.Should().Be(10);
    }

    [Fact]
    public async Task ALiveLine_IsRefused()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing(
            "AML",
            "PLALMTL00023",
            mic: "XWAR",
            country: "PL",
            currency: "PLN"
        );

        var written = await Writer(db)
            .WriteRetiredHistory(
                db.Reference(issuer),
                Alumetal(),
                LocalToday,
                CancellationToken.None
            );

        written.Should().Be(RetiredHistoryWrite.Refused);
        db.Prices(db.ListingOf(issuer).Id).Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnverifiedLine_IsRefused()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = RetiredLineServiceTests.SeedRetired(
            db,
            "ALUMETAL",
            new DateOnly(2023, 11, 27),
            EquityIdentityState.Legacy
        );

        var written = await Writer(db)
            .WriteRetiredHistory(
                db.Reference(issuer),
                Alumetal(),
                LocalToday,
                CancellationToken.None
            );

        written.IdentityRefused.Should().BeTrue();
    }

    [Fact]
    public async Task AHistoryInAnotherCurrency_IsRefused()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = RetiredLineServiceTests.SeedRetired(
            db,
            "ALUMETAL",
            new DateOnly(2023, 11, 27)
        );
        var rows = Alumetal()
            .Select(row => row with { Result = row.Result with { Currency = "EUR" } })
            .ToList();

        var written = await Writer(db)
            .WriteRetiredHistory(db.Reference(issuer), rows, LocalToday, CancellationToken.None);

        written.IdentityRefused.Should().BeTrue();
        db.Prices(db.ListingOf(issuer).Id).Should().BeEmpty();
    }
}
