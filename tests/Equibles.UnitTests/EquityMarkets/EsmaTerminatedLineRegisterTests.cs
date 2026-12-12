using System.Net;
using System.Text;
using Equibles.Integrations.Esma;
using Equibles.UnitTests.DelayedTrades;

namespace Equibles.UnitTests.EquityMarkets;

/// <summary>
/// Contract: the register's terminated share lines of a venue are listed whole, page by page, as the latest version of
/// each (ISIN, venue) record, with the issuer's LEI, the trading dates and the issuer-request flag; a record that reads
/// wrong refuses the listing, and an answer from another host is refused. The listing is asked unsorted (a sorted one
/// times out at the register), so one whose pages repeat a document or whose total moves is refused.
/// </summary>
public class EsmaTerminatedLineRegisterTests
{
    private static readonly DateOnly Since = new(2020, 1, 1);

    private static string Fixture() =>
        File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "EquityMarkets",
                "Firds",
                "register.terminated.XWAR.json"
            )
        );

    private static EsmaTerminatedLineRegister Register(DelayedTradeTestHandler handler) =>
        new(new HttpClient(handler)) { PageDelay = TimeSpan.Zero };

    [Fact]
    public async Task ListTerminatedShares_KeepsTheLatestVersionOfEachRecord()
    {
        var handler = new DelayedTradeTestHandler([
            (HttpStatusCode.OK, Encoding.UTF8.GetBytes(Fixture()), null),
        ]);

        var records = await Register(handler)
            .ListTerminatedShares(["XWAR"], Since, CancellationToken.None);

        records
            .Select(record => record.Isin)
            .Should()
            .Equal(
                ["DE000TLX1005", "GB00B1YKG049", "PLALMTL00023"],
                "the four older versions of the GB record are replaced ones"
            );
        var alumetal = records.Single(record => record.Isin == "PLALMTL00023");
        alumetal.Mic.Should().Be("XWAR");
        alumetal.Cfi.Should().Be("ESVUFB");
        alumetal.Lei.Should().Be("2594004BZJVEE3TFD078");
        alumetal.FullName.Should().Be("ALUMETAL");
        alumetal.Currency.Should().Be("PLN");
        alumetal.IssuerRequested.Should().BeTrue();
        alumetal.TradingStartedAt.Should().Be(new DateTime(2014, 7, 17, 0, 0, 0, DateTimeKind.Utc));
        alumetal.TerminatedAt.Should().Be(new DateTime(2023, 11, 27, 23, 59, 59, DateTimeKind.Utc));
        alumetal.RelevantTradingVenue.Should().Be("XWAR");
        var url = handler.Requests.Single();
        url.Host.Should().Be("registers.esma.europa.eu");
        var query = Uri.UnescapeDataString(url.Query);
        query.Should().Contain("q=mic:(XWAR)");
        query.Should().Contain("fq=status:TERM");
        query.Should().Contain("fq=gnr_cfi_code:(ES* OR EP*)");
        query.Should().Contain("fq=mrkt_trdng_trmination_date:[2020-01-01T00:00:00Z TO *]");
        query.Should().Contain("start=0");
        query.Should().NotContain("sort=", "a sorted listing times out at the register's gateway");
    }

    [Fact]
    public async Task ListTerminatedShares_PagesUntilTheStatedTotal()
    {
        // The recorded answer split in two: the register states a total above what one page returned.
        var whole = Fixture();
        var first = whole.Replace("\"numFound\":7", "\"numFound\":14", StringComparison.Ordinal);
        var handler = new DelayedTradeTestHandler([
            (HttpStatusCode.OK, Encoding.UTF8.GetBytes(first), null),
            (HttpStatusCode.OK, Encoding.UTF8.GetBytes(OtherDocuments(first)), null),
        ]);

        var records = await Register(handler)
            .ListTerminatedShares(["XWAR"], Since, CancellationToken.None);

        handler.Requests.Should().HaveCount(2);
        Uri.UnescapeDataString(handler.Requests[1].Query).Should().Contain("start=7");
        records.Should().HaveCount(6);
    }

    // The same page under other document ids, as a second page of the listing would carry.
    private static string OtherDocuments(string page) =>
        page.Replace("\"id\":\"", "\"id\":\"9", StringComparison.Ordinal);

    [Fact]
    public async Task ListTerminatedShares_APageThatRepeatsADocument_RefusesTheListing()
    {
        // An unsorted listing can hand the same documents to two pages; what it then left out is unknown.
        var page = Fixture().Replace("\"numFound\":7", "\"numFound\":14", StringComparison.Ordinal);
        var handler = new DelayedTradeTestHandler([
            (HttpStatusCode.OK, Encoding.UTF8.GetBytes(page), null),
            (HttpStatusCode.OK, Encoding.UTF8.GetBytes(page), null),
        ]);

        var list = () =>
            Register(handler).ListTerminatedShares(["XWAR"], Since, CancellationToken.None);

        await list.Should().ThrowAsync<InvalidDataException>().WithMessage("*repeated a record*");
    }

    [Fact]
    public async Task ListTerminatedShares_ATotalThatMovesBetweenPages_RefusesTheListing()
    {
        var first = Fixture()
            .Replace("\"numFound\":7", "\"numFound\":14", StringComparison.Ordinal);
        var second = OtherDocuments(
            Fixture().Replace("\"numFound\":7", "\"numFound\":15", StringComparison.Ordinal)
        );
        var handler = new DelayedTradeTestHandler([
            (HttpStatusCode.OK, Encoding.UTF8.GetBytes(first), null),
            (HttpStatusCode.OK, Encoding.UTF8.GetBytes(second), null),
        ]);

        var list = () =>
            Register(handler).ListTerminatedShares(["XWAR"], Since, CancellationToken.None);

        await list.Should().ThrowAsync<InvalidDataException>().WithMessage("*changed while*");
    }

    [Fact]
    public async Task ListTerminatedShares_ARecordWithoutAValidIsin_RefusesTheListing()
    {
        var broken = Fixture()
            .Replace(
                "\"isin\":\"PLALMTL00023\"",
                "\"isin\":\"PLALMTL00024\"",
                StringComparison.Ordinal
            );
        var handler = new DelayedTradeTestHandler([
            (HttpStatusCode.OK, Encoding.UTF8.GetBytes(broken), null),
        ]);

        var list = () =>
            Register(handler).ListTerminatedShares(["XWAR"], Since, CancellationToken.None);

        await list.Should().ThrowAsync<InvalidDataException>().WithMessage("*valid identifier*");
    }

    [Fact]
    public async Task ListTerminatedShares_AnAnswerFromAnotherHost_IsRefused()
    {
        var handler = new DelayedTradeTestHandler([
            (
                HttpStatusCode.OK,
                Encoding.UTF8.GetBytes(Fixture()),
                new Uri("https://example.com/solr")
            ),
        ]);

        var list = () =>
            Register(handler).ListTerminatedShares(["XWAR"], Since, CancellationToken.None);

        await list.Should().ThrowAsync<InvalidDataException>().WithMessage("*another host*");
    }
}
