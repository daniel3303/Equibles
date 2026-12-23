using System.Net;
using System.Text.Json.Nodes;
using Equibles.Integrations.Gleif;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Gleif;

public class GleifEntityClientTests
{
    private static Task<string> Fixture(string name) =>
        File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Gleif", name));

    private static GleifEntityClient Client(HttpClient http) =>
        new(http, NullLogger<GleifEntityClient>.Instance);

    // Samsung Electronics files its legal name in Korean; the English name is only an other name.
    [Fact]
    public async Task Search_ReadsLegalOtherAndTransliteratedNames_WithCommasStrippedFromTheQuery()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, await Fixture("samsung-electronics-fulltext.json")),
        ]);
        using var http = new HttpClient(handler);

        var search = await Client(http).Search("Samsung Electronics Co., Ltd.");

        handler
            .Requests.Should()
            .Equal(
                new Uri(
                    "https://api.gleif.org/api/v1/lei-records?filter%5Bfulltext%5D=Samsung%20Electronics%20Co.%20Ltd.&page%5Bsize%5D=10"
                )
            );
        search.Total.Should().Be(3);
        search
            .Entities.Select(entity => entity.LegalEntityIdentifier)
            .Should()
            .Equal("9884007ER46L6N7EI764", "988400SM6BU7Q5ZQRV92", "2549000PB5BA9MOMBQ96");
        var parent = search.Entities[0];
        parent.LegalName.Should().Be("삼성전자(주)");
        parent.Country.Should().Be("KR");
        parent.Category.Should().Be("GENERAL");
        parent.EntityStatus.Should().Be("ACTIVE");
        parent
            .OtherNames.Should()
            .ContainSingle(name =>
                name.Name == "SAMSUNG ELECTRONICS CO., LTD" && !name.IsTransliterated
            );
        search
            .Entities[2]
            .OtherNames.Should()
            .Contain(name =>
                name.Name == "SAMSUNG ELECTRONICS TAIWAN CO., LTD." && name.IsTransliterated
            );
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData(" , ", 10)]
    [InlineData("Samsung", 0)]
    [InlineData("Samsung", 21)]
    public async Task Search_RefusesAnEmptyNameOrPageSize_WithoutARequest(string name, int max)
    {
        var handler = new ReplyHandler([]);
        using var http = new HttpClient(handler);

        var search = () => Client(http).Search(name, max);

        await search.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    // Two of the five suggestions carry no LEI, and GLEIF answers the batch in reverse order.
    [Fact]
    public async Task Suggest_ReadsEachSuggestedEntityInSuggestionOrder_SkippingNamesWithoutAnLei()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, await Fixture("samsung-electronics-autocomplete.json")),
            (HttpStatusCode.OK, await Fixture("samsung-electronics-lei-records.json")),
        ]);
        using var http = new HttpClient(handler);

        var entities = await Client(http).Suggest("Samsung Electronics Co., Ltd.");

        handler
            .Requests.Should()
            .Equal(
                new Uri(
                    "https://api.gleif.org/api/v1/autocompletions?field=fulltext&q=Samsung%20Electronics%20Co.%20Ltd."
                ),
                new Uri(
                    "https://api.gleif.org/api/v1/lei-records?filter%5Blei%5D=254900SHHC9DE6P8N928,2549000PB5BA9MOMBQ96,254900UDOY5DHMH56386&page%5Bsize%5D=3"
                )
            );
        entities
            .Select(entity => entity.LegalEntityIdentifier)
            .Should()
            .Equal("254900SHHC9DE6P8N928", "2549000PB5BA9MOMBQ96", "254900UDOY5DHMH56386");
        entities[1].LegalName.Should().Be("台灣三星電子股份有限公司");
        entities[1].EntityStatus.Should().Be("ACTIVE");
    }

    [Fact]
    public async Task Suggest_ReadsNoRecords_WhenNoSuggestionCarriesAnLei()
    {
        var body = JsonNode.Parse(await Fixture("samsung-electronics-autocomplete.json"));
        var suggestions = body["data"].AsArray();
        foreach (var suggestion in suggestions.ToList())
        {
            if (suggestion["relationships"] != null)
                suggestions.Remove(suggestion);
        }
        var handler = new ReplyHandler([(HttpStatusCode.OK, body.ToJsonString())]);
        using var http = new HttpClient(handler);

        var entities = await Client(http).Suggest("Samsung Electronics Co., Ltd.");

        entities.Should().BeEmpty();
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Suggest_RefusesASuggestionWithAMalformedLei()
    {
        var body = JsonNode.Parse(await Fixture("samsung-electronics-autocomplete.json"));
        body["data"][1]["relationships"]["lei-records"]["data"]["id"] = "254900SHHC9DE6P8N92";
        using var http = new HttpClient(
            new ReplyHandler([(HttpStatusCode.OK, body.ToJsonString())])
        );

        var suggest = () => Client(http).Suggest("Samsung Electronics");

        await suggest.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task GetEntities_RefusesARecordThatWasNotRequested()
    {
        using var http = new HttpClient(
            new ReplyHandler([
                (HttpStatusCode.OK, await Fixture("samsung-electronics-lei-records.json")),
            ])
        );

        var entities = () =>
            Client(http).GetEntities(["254900SHHC9DE6P8N928", "2549000PB5BA9MOMBQ96"]);

        await entities.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(21)]
    [InlineData(-1)]
    public async Task GetEntities_RefusesAnEmptyOversizedOrInvalidList_WithoutARequest(int count)
    {
        var leis =
            count < 0
                ? ["254900SHHC9DE6P8N92"]
                : Enumerable
                    .Range(0, count)
                    .Select(i => "254900SHHC9DE6P8N" + i.ToString("D3"))
                    .ToList();
        var handler = new ReplyHandler([]);
        using var http = new HttpClient(handler);

        var entities = () => Client(http).GetEntities(leis);

        await entities.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task GetUltimateParent_ReadsTheTopOfTheChain()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, await Fixture("aws-ultimate-parent.json")),
        ]);
        using var http = new HttpClient(handler);

        var parent = await Client(http).GetUltimateParent("2549000I2PRQGGIGCA75");

        parent.LegalEntityIdentifier.Should().Be("ZXTILKJKG63JELOEG630");
        parent.LegalName.Should().Be("AMAZON.COM, INC.");
        parent.Country.Should().Be("US");
        handler
            .Requests.Should()
            .Equal(
                new Uri(
                    "https://api.gleif.org/api/v1/lei-records/2549000I2PRQGGIGCA75/ultimate-parent"
                )
            );
    }

    [Fact]
    public async Task GetDirectParent_ReadsTheImmediateParent()
    {
        using var http = new HttpClient(
            new ReplyHandler([(HttpStatusCode.OK, await Fixture("google-direct-parent.json"))])
        );

        var parent = await Client(http).GetDirectParent("7ZW8QJWVPR4P1J1KQY45");

        parent.LegalEntityIdentifier.Should().Be("5493006MHB84DD0ZWV18");
    }

    // GLEIF answers 404 for an entity that reports no parent, such as Alphabet itself.
    [Fact]
    public async Task GetUltimateParent_ReadsNotFoundAsNoParent()
    {
        using var http = new HttpClient(
            new ReplyHandler([
                (HttpStatusCode.NotFound, await Fixture("alphabet-ultimate-parent-404.json")),
            ])
        );

        (await Client(http).GetUltimateParent("5493006MHB84DD0ZWV18")).Should().BeNull();
    }

    [Fact]
    public async Task GetUltimateParent_ThrowsOnAFailureOtherThanNotFound()
    {
        using var http = new HttpClient(new ReplyHandler([(HttpStatusCode.Forbidden, "")]));

        var parent = () => Client(http).GetUltimateParent("5493006MHB84DD0ZWV18");

        (await parent.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetUltimateParent_RefusesAnEntityNamedAsItsOwnParent()
    {
        using var http = new HttpClient(
            new ReplyHandler([(HttpStatusCode.OK, await Fixture("aws-ultimate-parent.json"))])
        );

        var parent = () => Client(http).GetUltimateParent("ZXTILKJKG63JELOEG630");

        await parent.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("wrong-id")]
    [InlineData("wrong-type")]
    [InlineData("missing-country")]
    public async Task GetDirectParent_RefusesARecordThatDisagreesWithItself(string scenario)
    {
        var body = JsonNode.Parse(await Fixture("google-direct-parent.json"));
        if (scenario == "wrong-id")
            body["data"]["id"] = "ZXTILKJKG63JELOEG630";
        if (scenario == "wrong-type")
            body["data"]["type"] = "isins";
        if (scenario == "missing-country")
            body["data"]["attributes"]["entity"]["legalAddress"].AsObject().Remove("country");
        using var http = new HttpClient(
            new ReplyHandler([(HttpStatusCode.OK, body.ToJsonString())])
        );

        var parent = () => Client(http).GetDirectParent("7ZW8QJWVPR4P1J1KQY45");

        await parent.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task GetEntity_RefusesAnotherEntitysRecord()
    {
        using var http = new HttpClient(
            new ReplyHandler([(HttpStatusCode.OK, await Fixture("aws-ultimate-parent.json"))])
        );

        var entity = () => Client(http).GetEntity("2549000I2PRQGGIGCA75");

        await entity.Should().ThrowAsync<InvalidDataException>();
    }

    // Toyota is filed in Japan's commercial register (RA000412) under 1803-01-018771, its corporate number less
    // the leading check digit.
    [Fact]
    public async Task GetRegistered_ReturnsTheOneActiveEntityTheRegisterFilesUnderTheNumber()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, await Fixture("toyota-registered-as.json")),
        ]);
        using var http = new HttpClient(handler);

        var entity = await Client(http).GetRegistered("RA000412", "1803-01-018771");

        handler
            .Requests.Should()
            .Equal(
                new Uri(
                    "https://api.gleif.org/api/v1/lei-records?filter%5Bentity.registeredAs%5D=1803-01-018771&page%5Bsize%5D=10"
                )
            );
        entity.LegalEntityIdentifier.Should().Be("5493006W3QUS5LMH6R84");
        entity.RegistrationAuthorityId.Should().Be("RA000412");
        entity.RegisteredAs.Should().Be("1803-01-018771");
        entity.Country.Should().Be("JP");
    }

    [Fact]
    public async Task GetRegistered_FindsNothingUnderAnotherAuthority()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, await Fixture("toyota-registered-as.json")),
        ]);
        using var http = new HttpClient(handler);

        (await Client(http).GetRegistered("RA000463", "1803-01-018771")).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"meta":{"pagination":{"total":0}},"data":[]}""")]
    [InlineData("""{"meta":{"pagination":{"total":11}},"data":[]}""")]
    public async Task GetRegistered_FindsNothingWhenGleifHoldsNoneOrMoreThanOnePage(string body)
    {
        var handler = new ReplyHandler([(HttpStatusCode.OK, body)]);
        using var http = new HttpClient(handler);

        (await Client(http).GetRegistered("RA000412", "1803-01-018771")).Should().BeNull();
    }

    [Fact]
    public async Task GetRegistered_FindsNothingWhenTwoActiveEntitiesShareTheNumber()
    {
        var record = JsonNode.Parse(await Fixture("toyota-registered-as.json"))!;
        var first = record["data"]![0]!;
        var second = first.DeepClone();
        second["id"] = "529900T8BM49AURSDO55";
        second["attributes"]!["lei"] = "529900T8BM49AURSDO55";
        record["data"]!.AsArray().Add(second);
        record["meta"]!["pagination"]!["total"] = 2;
        var handler = new ReplyHandler([(HttpStatusCode.OK, record.ToJsonString())]);
        using var http = new HttpClient(handler);

        (await Client(http).GetRegistered("RA000412", "1803-01-018771")).Should().BeNull();
    }

    // GLEIF files Vale under Rio de Janeiro's board of trade (RA000053) with its CNPJ as the number; other Brazilian
    // companies sit under the federal revenue or another state's board, all with the CNPJ.
    [Fact]
    public async Task GetRegisteredInJurisdiction_ReturnsTheEntityWhicheverRegisterOfTheCountryFilesIt()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, await Fixture("vale-registered-as.json")),
        ]);
        using var http = new HttpClient(handler);

        var entity = await Client(http).GetRegisteredInJurisdiction("BR", "33.592.510/0001-54");

        handler
            .Requests.Should()
            .Equal(
                new Uri(
                    "https://api.gleif.org/api/v1/lei-records?filter%5Bentity.registeredAs%5D=33.592.510%2F0001-54&page%5Bsize%5D=10"
                )
            );
        entity.LegalEntityIdentifier.Should().Be("254900SMTWBX7RU2SR20");
        entity.RegistrationAuthorityId.Should().Be("RA000053");
        entity.Jurisdiction.Should().Be("BR");
    }

    [Theory]
    [InlineData("PT", "BR")]
    [InlineData("BR", "BR-RJ")]
    [InlineData("BR", "BRX")]
    public async Task GetRegisteredInJurisdiction_MatchesTheCountryOrItsSubdivisionOnly(
        string country,
        string jurisdiction
    )
    {
        var record = JsonNode.Parse(await Fixture("vale-registered-as.json"))!;
        record["data"]![0]!["attributes"]!["entity"]!["jurisdiction"] = jurisdiction;
        var handler = new ReplyHandler([(HttpStatusCode.OK, record.ToJsonString())]);
        using var http = new HttpClient(handler);

        var entity = await Client(http).GetRegisteredInJurisdiction(country, "33.592.510/0001-54");

        (entity != null).Should().Be(jurisdiction == "BR-RJ");
    }

    [Fact]
    public async Task GetRegisteredInJurisdiction_FindsNothingWhenTwoActiveEntitiesShareTheNumber()
    {
        var record = JsonNode.Parse(await Fixture("vale-registered-as.json"))!;
        var second = record["data"]![0]!.DeepClone();
        second["id"] = "529900T8BM49AURSDO55";
        second["attributes"]!["lei"] = "529900T8BM49AURSDO55";
        record["data"]!.AsArray().Add(second);
        record["meta"]!["pagination"]!["total"] = 2;
        var handler = new ReplyHandler([(HttpStatusCode.OK, record.ToJsonString())]);
        using var http = new HttpClient(handler);

        (await Client(http).GetRegisteredInJurisdiction("BR", "33.592.510/0001-54"))
            .Should()
            .BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("br")]
    [InlineData("BRA")]
    public async Task GetRegisteredInJurisdiction_RefusesAMalformedCountry_WithoutARequest(
        string country
    )
    {
        var handler = new ReplyHandler([]);
        using var http = new HttpClient(handler);

        var lookup = () => Client(http).GetRegisteredInJurisdiction(country, "33.592.510/0001-54");

        await lookup.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "1803-01-018771")]
    [InlineData("412", "1803-01-018771")]
    [InlineData("RA000412", " ")]
    public async Task GetRegistered_RefusesAMalformedAuthorityOrNumber_WithoutARequest(
        string authority,
        string number
    )
    {
        var handler = new ReplyHandler([]);
        using var http = new HttpClient(handler);

        var lookup = () => Client(http).GetRegistered(authority, number);

        await lookup.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    // iShares Core MSCI World UCITS ETF is run by BlackRock's Irish management company and sits in iShares III plc.
    [Fact]
    public async Task GetFundManager_ReadsTheFundsManagementCompany()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, await Fixture("ishares-world-fund-manager.json")),
        ]);
        using var http = new HttpClient(handler);

        var manager = await Client(http).GetFundManager("549300QS4Q1IT6XCA514");

        manager.LegalEntityIdentifier.Should().Be("5493004330BCAPB3GT42");
        manager.LegalName.Should().Be("BLACKROCK ASSET MANAGEMENT IRELAND LIMITED");
        handler
            .Requests.Should()
            .Equal(
                new Uri(
                    "https://api.gleif.org/api/v1/lei-records/549300QS4Q1IT6XCA514/fund-manager"
                )
            );
    }

    [Fact]
    public async Task GetUmbrellaFund_ReadsTheSubFundsUmbrella()
    {
        using var http = new HttpClient(
            new ReplyHandler([
                (HttpStatusCode.OK, await Fixture("ishares-world-umbrella-fund.json")),
            ])
        );

        var umbrella = await Client(http).GetUmbrellaFund("549300QS4Q1IT6XCA514");

        umbrella.LegalEntityIdentifier.Should().Be("549300PZLRJB7M8H1057");
        umbrella.Category.Should().Be("FUND");
    }

    [Fact]
    public async Task GetFundManager_ReadsNotFoundAsNoManager()
    {
        using var http = new HttpClient(
            new ReplyHandler([
                (HttpStatusCode.NotFound, await Fixture("alphabet-ultimate-parent-404.json")),
            ])
        );

        (await Client(http).GetFundManager("5493006MHB84DD0ZWV18")).Should().BeNull();
    }

    [Fact]
    public async Task GetFundManager_RefusesAFundNamedAsItsOwnManager()
    {
        using var http = new HttpClient(
            new ReplyHandler([
                (HttpStatusCode.OK, await Fixture("ishares-world-fund-manager.json")),
            ])
        );

        var manager = () => Client(http).GetFundManager("5493004330BCAPB3GT42");

        await manager.Should().ThrowAsync<InvalidDataException>();
    }

    // GLEIF relates BlackRock's share to BlackRock, Inc., and Bassett Furniture's to no one, although FIRDS files the
    // latter under the LEIs of the firms that had it admitted to two trading venues.
    [Fact]
    public async Task GetIsinIssuer_ReadsTheOneEntityGleifRelatesTheIsinTo_OrNone()
    {
        var handler = new ReplyHandler([
            (HttpStatusCode.OK, await Fixture("blackrock-isin-issuer.json")),
            (HttpStatusCode.OK, await Fixture("bassett-isin-issuer.json")),
        ]);
        using var http = new HttpClient(handler);

        var blackRock = await Client(http).GetIsinIssuer("US09290D1019");
        var bassett = await Client(http).GetIsinIssuer("US0702031040");

        blackRock.LegalEntityIdentifier.Should().Be("529900VBK42Y5HHRMD23");
        bassett.Should().BeNull();
        handler
            .Requests[0]
            .Should()
            .Be(new Uri("https://api.gleif.org/api/v1/lei-records?filter%5Bisin%5D=US09290D1019"));
    }

    [Fact]
    public async Task GetIsinIssuer_NamesNoIssuer_WhenGleifRelatesSeveral()
    {
        var body = JsonNode.Parse(await Fixture("blackrock-isin-issuer.json"));
        var records = body["data"].AsArray();
        records.Add(records[0].DeepClone());
        using var http = new HttpClient(
            new ReplyHandler([(HttpStatusCode.OK, body.ToJsonString())])
        );

        var issuer = await Client(http).GetIsinIssuer("US09290D1019");

        issuer.Should().BeNull();
    }

    [Fact]
    public async Task GetIsinIssuer_RefusesAMalformedIsin_WithoutARequest()
    {
        var handler = new ReplyHandler([]);
        using var http = new HttpClient(handler);

        var issuer = () => Client(http).GetIsinIssuer("US09290D1018");

        await issuer.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    // Serves each queued status and body in order.
    private sealed class ReplyHandler(IEnumerable<(HttpStatusCode Status, string Body)> replies)
        : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _replies = new(replies);
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request.RequestUri);
            if (_replies.Count == 0)
                throw new InvalidOperationException("Unexpected HTTP request.");
            var reply = _replies.Dequeue();
            return Task.FromResult(
                new HttpResponseMessage(reply.Status)
                {
                    Content = new StringContent(reply.Body),
                    RequestMessage = request,
                }
            );
        }
    }
}
