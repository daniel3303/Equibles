using System.Net;
using System.Text;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.OpenFigi;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace Equibles.IntegrationTests.EquityMarkets;

[Collection(ParadeDbCollection.Name)]
public class IsinShareClassLookupImporterTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Isin = "NL0000235190";

    // OpenFIGI's own answer for Airbus's two jobs: the US composite line, then the over-the-counter quote.
    private const string Answer = """
        [{"data":[{"figi":"BBG000BJJR23","name":"AIRBUS SE","ticker":"EADSF","exchCode":"US","compositeFIGI":"BBG000BJJR23","securityType":"Common Stock","marketSector":"Equity","shareClassFIGI":"BBG001S8TFZ6","securityType2":"Common Stock","securityDescription":"EADSF"}]},
         {"data":[{"figi":"BBG000BJJYG3","name":"AIRBUS SE","ticker":"EADSF","exchCode":"UV","compositeFIGI":"BBG000BJJR23","securityType":"Common Stock","marketSector":"Equity","shareClassFIGI":"BBG001S8TFZ6","securityType2":"Common Stock","securityDescription":"EADSF"}]}]
        """;

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddScoped<IsinShareClassLookupRepository>()
            .BuildServiceProvider();

    private IsinShareClassLookupImporter Importer(ServiceProvider services, Reply reply) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            new OpenFigiClient(new HttpClient(reply), NullLogger<OpenFigiClient>())
            {
                Pace = new RateLimiter(100, TimeSpan.FromMilliseconds(1)),
            },
            NullLogger<IsinShareClassLookupImporter>()
        );

    private static Task<Guid> SeedListing(ServiceProvider services) =>
        new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        ).ImportListing(
            new EquityDirectoryListingInput
            {
                Source = "venue-directory",
                SourceIssuerIdentifier = "security:" + Isin,
                IssuerName = "AIRBUS",
                SourceSecurityIdentifier = Isin,
                SourceListingIdentifier = Isin,
                Isin = Isin,
                RelatedIsins = [Isin],
                Ticker = "AIR",
                MarketIdentifierCode = "XPAR",
                MarketCountryCode = "FR",
                TradingCurrency = "EUR",
                QuoteUnitMultiplier = 1m,
                SourceUrl = "https://example.org/venue/securities",
                PayloadJson = "{\"code\":\"AIR\"}",
            }
        );

    [Fact]
    public async Task RecordsTheUsLineAsEvidenceAndWaitsForTheRefresh()
    {
        await using var services = Services();
        await SeedListing(services);
        var reply = new Reply(HttpStatusCode.OK, Answer);
        var importer = Importer(services, reply);

        (await importer.Refresh(CancellationToken.None)).Should().Be(1);
        (await importer.Refresh(CancellationToken.None)).Should().Be(0);

        reply.Bodies.Should().ContainSingle().Which.Should().Contain("\"exchCode\":\"UV\"");
        DbContext.ChangeTracker.Clear();
        var lookup = await DbContext.Set<IsinShareClassLookup>().SingleAsync();
        lookup.ShareClassFigi.Should().Be("BBG001S8TFZ6");
        lookup.UsTickers.Should().Equal("EADSF");
        lookup.UsSecurityType.Should().Be("Common Stock");
        lookup.QuotedOverTheCounter.Should().BeTrue();
        lookup.NextAttemptAt.Should().BeAfter(DateTime.UtcNow.AddDays(29));
        var evidence = await DbContext
            .Set<EquityDirectorySourceRecord>()
            .SingleAsync(row => row.Id == lookup.SourceRecordId);
        evidence.Source.Should().Be(IsinShareClassLookupImporter.EvidenceSource);
        evidence.SourceRecordKey.Should().Be(Isin);
    }

    [Fact]
    public async Task AnOutageKeepsTheIsinDueTheNextDayWithoutEvidence()
    {
        await using var services = Services();
        await SeedListing(services);
        var importer = Importer(services, new Reply(HttpStatusCode.BadRequest, "[]"));

        (await importer.Refresh(CancellationToken.None)).Should().Be(1);

        DbContext.ChangeTracker.Clear();
        var lookup = await DbContext.Set<IsinShareClassLookup>().SingleAsync();
        lookup.SourceRecordId.Should().BeNull();
        lookup.LastError.Should().NotBeNullOrEmpty();
        lookup
            .NextAttemptAt.Should()
            .BeCloseTo(DateTime.UtcNow.AddDays(1), TimeSpan.FromMinutes(5));
    }

    // OpenFIGI's own answer for SPY's ISIN, which no security held: the US composite line, and no over-the-counter quote.
    private const string FundAnswer = """
        [{"data":[{"figi":"BBG000BDTBL9","name":"SS SPDR S&P 500 ETF TRUST-US","ticker":"SPY","exchCode":"US","compositeFIGI":"BBG000BDTBL9","securityType":"ETP","marketSector":"Equity","shareClassFIGI":"BBG001S72SM3","securityType2":"Mutual Fund","securityDescription":"SPY"}]},
         {"warning":"No identifier found."}]
        """;

    // A caller asks about ISINs no security holds, such as those funds state; one whose check digit fails is never
    // asked, and an answered one is not asked again until its refresh.
    [Fact]
    public async Task LooksUpNamedIsinsOnceUntilTheirRefresh()
    {
        await using var services = Services();
        var reply = new Reply(HttpStatusCode.OK, FundAnswer);
        var importer = Importer(services, reply);

        (await importer.LookUp(["US78462F1030", "US78462F1031"], CancellationToken.None))
            .Should()
            .Be(1);
        (await importer.LookUp(["US78462F1030"], CancellationToken.None)).Should().Be(0);
        (
            await importer.LookUp(
                ["US78462F1030"],
                CancellationToken.None,
                answeredSince: DateTime.UtcNow.AddMinutes(-5)
            )
        )
            .Should()
            .Be(0);

        reply.Bodies.Should().ContainSingle();
        DbContext.ChangeTracker.Clear();
        var lookup = await DbContext.Set<IsinShareClassLookup>().SingleAsync();
        (lookup.Isin, lookup.ShareClassFigi, lookup.UsSecurityType, lookup.QuotedOverTheCounter)
            .Should()
            .Be(("US78462F1030", "BBG001S72SM3", "Mutual Fund", false));
        lookup.UsTickers.Should().Equal("SPY");

        // A caller acting only on a current answer has one answered before its pass asked again.
        (
            await importer.LookUp(
                ["US78462F1030"],
                CancellationToken.None,
                answeredSince: DateTime.UtcNow.AddMinutes(1)
            )
        )
            .Should()
            .Be(1);
        reply.Bodies.Should().HaveCount(2);
    }

    // An issuer holding a CIK is asked about only once it also holds a US line on a security without an ISIN: the
    // same share's US line, split from it. Only a share trading outside the US can be that home; a US share beside
    // the issuer's other US lines never is.
    [Fact]
    public async Task AsksAboutTheShareOfAnSecIssuerWhoseUsLineHoldsNoIsin()
    {
        await using var services = Services();
        await SeedListing(services);
        var issuer = await DbContext.Set<EquityIssuer>().SingleAsync();
        issuer.Cik = "0001378580";
        DbContext.Add(
            new EquitySecurity
            {
                EquityIssuerId = issuer.Id,
                Isin = "US0378331005",
                Listings =
                [
                    new EquityListing
                    {
                        Ticker = "AAPL",
                        MarketCountryCode = "US",
                        Active = true,
                    },
                ],
            }
        );
        await DbContext.SaveChangesAsync();
        var reply = new Reply(HttpStatusCode.OK, Answer);
        var importer = Importer(services, reply);

        (await importer.Refresh(CancellationToken.None)).Should().Be(0);

        DbContext.Add(
            new EquitySecurity
            {
                EquityIssuerId = issuer.Id,
                Listings =
                [
                    new EquityListing
                    {
                        Ticker = "EADSF",
                        MarketCountryCode = "US",
                        Active = true,
                    },
                ],
            }
        );
        var paris = await DbContext
            .Set<EquityListing>()
            .SingleAsync(line => line.MarketIdentifierCode == "XPAR");
        paris.IsSecondLine = true;
        await DbContext.SaveChangesAsync();

        (await importer.Refresh(CancellationToken.None))
            .Should()
            .Be(0, "a second line does not make a share trade outside the US");

        paris.IsSecondLine = false;
        await DbContext.SaveChangesAsync();

        (await importer.Refresh(CancellationToken.None)).Should().Be(1);
        reply.Bodies.Should().ContainSingle().Which.Should().Contain(Isin);
    }

    // Airbus's over-the-counter answer is missing from every reply. Its composite line alone would read as a share with no
    // US quote, and the next ISIN's answers would move into its place.
    [Fact]
    public async Task AHalfAnsweredIsinIsRetriedTheNextDayAndItsBatchIsStored()
    {
        await using var services = Services();
        var reply = new Reply(HttpStatusCode.OK, null)
        {
            Answers =
            {
                [Isin + "|US"] = JArray.Parse(Answer)[0],
                ["US78462F1030|US"] = JArray.Parse(FundAnswer)[0],
                ["US78462F1030|UV"] = JArray.Parse(FundAnswer)[1],
            },
        };

        (await Importer(services, reply).LookUp([Isin, "US78462F1030"], CancellationToken.None))
            .Should()
            .Be(2);

        DbContext.ChangeTracker.Clear();
        var airbus = await DbContext
            .Set<IsinShareClassLookup>()
            .SingleAsync(row => row.Isin == Isin);
        (airbus.CheckedAt, airbus.SourceRecordId, airbus.ShareClassFigi)
            .Should()
            .Be((null, null, null));
        airbus.LastError.Should().NotBeNullOrEmpty();
        airbus
            .NextAttemptAt.Should()
            .BeCloseTo(DateTime.UtcNow.AddDays(1), TimeSpan.FromMinutes(5));
        var fund = await DbContext
            .Set<IsinShareClassLookup>()
            .SingleAsync(row => row.Isin == "US78462F1030");
        (fund.ShareClassFigi, fund.QuotedOverTheCounter, fund.LastError)
            .Should()
            .Be(("BBG001S72SM3", false, null));
        fund.UsTickers.Should().Equal("SPY");
    }

    private sealed class Reply(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        // Without a fixed body: the answer of each asked "isin|exchange", and none for one not named here.
        public Dictionary<string, JToken> Answers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var content =
                body
                ?? new JArray(
                    JArray
                        .Parse(Bodies[^1])
                        .Select(job =>
                            Answers.GetValueOrDefault(job["idValue"] + "|" + job["exchCode"])
                        )
                        .Where(answer => answer != null)
                ).ToString();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json"),
            };
        }
    }
}
