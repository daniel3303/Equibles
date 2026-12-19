using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class SecEdgarClientSubmissionsTests
{
    private const string Cik = "0001234567";
    private const string IndexFile = "CIK0001234567.json";
    private const string PageOne = "CIK0001234567-submissions-001.json";
    private const string PageTwo = "CIK0001234567-submissions-002.json";
    private const string PageThree = "CIK0001234567-submissions-003.json";
    private const string RecentAccession = "0002000000-24-000001";
    private const string HistoricalAccession = "0001234567-23-000004";
    private const string IndexMissingAccessionColumnJson = """
        {"cik":"1234567","filings":{"recent":{"filingDate":["2024-01-10"]},
        "files":[{"name":"CIK0001234567-submissions-001.json"}]}}
        """;
    private const string ArchiveOnlyIndexJson = """
        {"cik":"1234567","filings":{"files":[{"name":"CIK0001234567-submissions-001.json"}]}}
        """;

    [Fact]
    public async Task GetSubmissionsIndex_RecordedSecIndex_PreservesReportedFilingSize()
    {
        const string filename = "CIK0001841610.json";
        var body = ReadFixture("ListingEvidence", filename);
        using var handler = new SubmissionsHandler(new() { [filename] = body });
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        var index = await sut.GetSubmissionsIndex("1841610");

        index.RecentFilings.Should().HaveCount(130);
        index.RecentFilings[0].AccessionNumber.Should().Be("0001185185-26-004172");
        index.RecentFilings[0].SizeBytes.Should().Be(208987);
        handler.Requests.Should().Equal(filename);
    }

    [Fact]
    public async Task GetSubmissions_RecordedRowsWithSimulatedPagination_PreservesEveryRowInOrder()
    {
        const string cik = "0001841610";
        const string filename = $"CIK{cik}.json";
        const string firstPageName = $"CIK{cik}-submissions-001.json";
        const string secondPageName = $"CIK{cik}-submissions-002.json";
        Range recentRows = ..46;
        Range firstPageRows = 44..89;
        Range secondPageRows = 87..;
        var recordedIndex = JsonNode.Parse(ReadFixture("ListingEvidence", filename));
        var columns = recordedIndex["filings"]["recent"].AsObject();
        var recordedRows = columns["accessionNumber"]
            .AsArray()
            .Select(
                (accession, i) =>
                    new SecSubmissionFiling(
                        accession.GetValue<string>(),
                        ReadRecordedDate(columns["filingDate"][i].GetValue<string>()),
                        ReadRecordedDate(columns["reportDate"][i].GetValue<string>()),
                        columns["form"][i].GetValue<string>(),
                        columns["primaryDocument"][i].GetValue<string>(),
                        columns["primaryDocDescription"][i].GetValue<string>(),
                        columns["items"][i].GetValue<string>(),
                        columns["fileNumber"][i].GetValue<string>(),
                        columns["size"][i].GetValue<long>()
                    )
            )
            .ToArray();

        // The recording lists no archive files.
        // The simulated pages repeat two rows at each boundary.
        var simulatedIndex = new JsonObject
        {
            ["cik"] = cik,
            ["filings"] = new JsonObject
            {
                ["recent"] = SliceRecordedColumns(columns, recentRows),
                ["files"] = new JsonArray(
                    new JsonObject { ["name"] = firstPageName },
                    new JsonObject { ["name"] = secondPageName }
                ),
            },
        };
        using var handler = new SubmissionsHandler(
            new()
            {
                [filename] = simulatedIndex.ToJsonString(),
                [firstPageName] = SliceRecordedColumns(columns, firstPageRows).ToJsonString(),
                [secondPageName] = SliceRecordedColumns(columns, secondPageRows).ToJsonString(),
            }
        );
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        var index = await sut.GetSubmissionsIndex(cik);
        var firstPage = await sut.GetSubmissionsArchivePage(cik, index.ArchivePages[0].Name);
        var secondPage = await sut.GetSubmissionsArchivePage(cik, index.ArchivePages[1].Name);

        recordedRows.Should().HaveCount(130);
        index.RecentFilings.Should().Equal(recordedRows[recentRows]);
        firstPage.Should().Equal(recordedRows[firstPageRows]);
        secondPage.Should().Equal(recordedRows[secondPageRows]);
        handler.Requests.Should().Equal(filename, firstPageName, secondPageName);
    }

    [Fact]
    public async Task GetSubmissionsIndex_MultiplePages_ListsOnlyTheIndexAndKeepsUnknownBounds()
    {
        using var handler = new SubmissionsHandler(SyntheticPages());
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        var index = await sut.GetSubmissionsIndex("1234567");

        index.Cik.Should().Be(Cik);
        index
            .ArchivePages.Should()
            .Equal(
                new SecSubmissionsArchivePage(
                    PageOne,
                    new(2023, 1, 1),
                    new(2024, 1, 10),
                    3,
                    5000000000
                ),
                new SecSubmissionsArchivePage(PageTwo, null, new(2022, 12, 31), 2, null),
                new SecSubmissionsArchivePage(PageThree, null, null, null, 0)
            );
        index
            .RecentFilings.Should()
            .Equal(
                new SecSubmissionFiling(
                    RecentAccession,
                    new(2024, 1, 10),
                    new(2023, 12, 31),
                    "10-K",
                    "recent.htm",
                    null,
                    "",
                    "001-12345",
                    4000000000
                ),
                new SecSubmissionFiling(
                    "0001234567-24-000002",
                    null,
                    null,
                    "8-K",
                    "eight.htm",
                    null,
                    "2.02,9.01",
                    null,
                    null
                ),
                new SecSubmissionFiling(
                    "0001234567-24-000003",
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    123
                )
            );
        handler.Requests.Should().Equal(IndexFile);
    }

    [Fact]
    public async Task GetSubmissionsArchivePage_OverlappingRaggedPages_KeepsCorrectionsAndOffsets()
    {
        using var handler = new SubmissionsHandler(SyntheticPages());
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        var first = await sut.GetSubmissionsArchivePage(Cik, PageOne);
        var second = await sut.GetSubmissionsArchivePage("1234567", PageTwo);
        var repeated = await sut.GetSubmissionsArchivePage("1234567", PageOne);

        first
            .Select(row => row.AccessionNumber)
            .Should()
            .Equal(RecentAccession, HistoricalAccession, HistoricalAccession);
        first[0].Form.Should().Be("10-K/A");
        first[0].PrimaryDocument.Should().Be("corrected.htm");
        first[1].SizeBytes.Should().BeNull();
        first[2]
            .Should()
            .Be(
                new SecSubmissionFiling(
                    HistoricalAccession,
                    null,
                    null,
                    "10-Q/A",
                    null,
                    null,
                    null,
                    null,
                    2000
                )
            );
        second
            .Should()
            .Equal(
                new SecSubmissionFiling(
                    HistoricalAccession,
                    new(2023, 11, 3),
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    3010
                ),
                new SecSubmissionFiling(
                    "0001234567-22-000005",
                    new(2022, 11, 3),
                    null,
                    "10-Q",
                    null,
                    null,
                    null,
                    null,
                    null
                )
            );
        repeated.Should().Equal(first);
        handler.Requests.Should().Equal(IndexFile, PageOne, PageTwo);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" 1234567")]
    [InlineData("0000000000")]
    [InlineData("00001234567")]
    [InlineData("１２３４５６７")]
    [InlineData("123/4567")]
    public async Task GetSubmissionsIndex_InvalidRequestedCik_RejectsBeforeHttp(string cik)
    {
        using var handler = new SubmissionsHandler(new());
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        await Assert.ThrowsAsync<ArgumentException>("cik", () => sut.GetSubmissionsIndex(cik));
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("../CIK0001234567-submissions-001.json")]
    [InlineData("https://data.sec.gov/submissions/CIK0001234567-submissions-001.json")]
    [InlineData("CIK0001234567-submissions-001.json?")]
    [InlineData("CIK0001234567-submissions-001%2ejson")]
    [InlineData("CIK0001234567-submissions-001.JSON")]
    [InlineData("CIK0001234567-submissions-01.json")]
    [InlineData("CIK0001234567-submissions-000.json")]
    [InlineData("CIK0007654321-submissions-001.json")]
    public async Task GetSubmissionsArchivePage_NonCanonicalName_RejectsBeforeHttp(string pageName)
    {
        using var handler = new SubmissionsHandler(new());
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        await Assert.ThrowsAsync<ArgumentException>(
            "pageName",
            () => sut.GetSubmissionsArchivePage(Cik, pageName)
        );
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSubmissionsArchivePage_CanonicalUnlistedName_RejectsAfterCheckingIndex()
    {
        using var handler = new SubmissionsHandler(SyntheticPages());
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        await Assert.ThrowsAsync<ArgumentException>(
            "pageName",
            () => sut.GetSubmissionsArchivePage(Cik, "CIK0001234567-submissions-004.json")
        );
        handler.Requests.Should().Equal(IndexFile);
    }

    [Fact]
    public async Task GetSubmissionsIndex_WrongCikInListedName_RejectsIndex()
    {
        const string body = """
            {"cik":"1234567","filings":{"files":[{"name":"CIK0007654321-submissions-001.json"}]}}
            """;
        using var handler = new SubmissionsHandler(new() { [IndexFile] = body });
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        await Assert.ThrowsAsync<InvalidDataException>(() => sut.GetSubmissionsIndex(Cik));
        handler.Requests.Should().Equal(IndexFile);
    }

    [Theory]
    [InlineData("""{"cik":"1234567"}""")]
    [InlineData("""{"cik":"1234567","filings":null}""")]
    [InlineData(IndexMissingAccessionColumnJson)]
    [InlineData("""{"cik":"1234567","filings":{"recent":{"accessionNumber":null}}}""")]
    public async Task GetSubmissions_MalformedIndex_RejectsBeforePageFetch(string body)
    {
        using var handler = new SubmissionsHandler(new() { [IndexFile] = body });
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        await Assert.ThrowsAsync<InvalidDataException>(() => sut.GetSubmissionsIndex(Cik));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => sut.GetSubmissionsArchivePage(Cik, PageOne)
        );
        handler.Requests.Should().Equal(IndexFile);
    }

    [Theory]
    [InlineData("""{"cik":"1234567","filings":{"recent":{"accessionNumber":[]},"files":[]}}""", 0)]
    [InlineData(ArchiveOnlyIndexJson, 1)]
    public async Task GetSubmissionsIndex_NoRecentRows_ReturnsListedPages(
        string body,
        int pageCount
    )
    {
        using var handler = new SubmissionsHandler(new() { [IndexFile] = body });
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        var index = await sut.GetSubmissionsIndex(Cik);

        index.RecentFilings.Should().BeEmpty();
        index.ArchivePages.Should().HaveCount(pageCount);
        handler.Requests.Should().Equal(IndexFile);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"cik":null}""")]
    [InlineData("""{"cik":" 1234567 "}""")]
    [InlineData("""{"cik":"7654321"}""")]
    public async Task GetSubmissionsArchivePage_InvalidIndexCik_RejectsBeforePageFetch(string body)
    {
        using var handler = new SubmissionsHandler(new() { [IndexFile] = body });
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => sut.GetSubmissionsArchivePage(Cik, PageOne)
        );
        handler.Requests.Should().Equal(IndexFile);
    }

    [Theory]
    [InlineData("""{"cik":null,"accessionNumber":[]}""")]
    [InlineData("""{"cik":7654321,"accessionNumber":[]}""")]
    public async Task GetSubmissionsArchivePage_InvalidSuppliedPageCik_RejectsResponse(string body)
    {
        var fixtures = SyntheticPages();
        fixtures[PageOne] = body;
        using var handler = new SubmissionsHandler(fixtures);
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => sut.GetSubmissionsArchivePage(Cik, PageOne)
        );
        handler.Requests.Should().Equal(IndexFile, PageOne);
    }

    [Fact]
    public async Task GetSubmissionsArchivePage_MissingAccessionColumn_RejectsResponse()
    {
        var fixtures = SyntheticPages();
        fixtures[PageOne] = """{"filingDate":["2024-01-10"]}""";
        using var handler = new SubmissionsHandler(fixtures);
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => sut.GetSubmissionsArchivePage(Cik, PageOne)
        );
        handler.Requests.Should().Equal(IndexFile, PageOne);
    }

    [Fact]
    public async Task GetSubmissionsArchivePage_DifferentCikSelected_EvictsPreviousIndexAndPage()
    {
        const string otherCik = "7654321";
        const string otherIndex = "CIK0007654321.json";
        const string otherPage = "CIK0007654321-submissions-001.json";
        var fixtures = SyntheticPages();
        fixtures[otherIndex] = """
            {"cik":7654321,"filings":{"files":[{"name":"CIK0007654321-submissions-001.json"}]}}
            """;
        fixtures[otherPage] = """{"accessionNumber":["0007654321-23-000001"]}""";
        using var handler = new SubmissionsHandler(fixtures);
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        var first = await sut.GetSubmissionsArchivePage(Cik, PageOne);
        var other = await sut.GetSubmissionsArchivePage(otherCik, otherPage);
        var returned = await sut.GetSubmissionsArchivePage(Cik, PageOne);

        first[0].AccessionNumber.Should().Be(RecentAccession);
        other.Should().ContainSingle().Which.AccessionNumber.Should().Be("0007654321-23-000001");
        returned.Should().Equal(first);
        handler
            .Requests.Should()
            .Equal(IndexFile, PageOne, otherIndex, otherPage, IndexFile, PageOne);
    }

    [Fact]
    public async Task GetSubmissionsArchivePage_PreviousReadEndsAfterCikSwitch_KeepsCurrentPage()
    {
        const string otherIndex = "CIK0007654321.json";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completePrevious = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var fixtures = SyntheticPages();
        fixtures[otherIndex] = """
            {"cik":7654321,"filings":{"recent":{"accessionNumber":[]},"files":[]}}
            """;
        var previousBody = fixtures[PageOne];
        fixtures[PageOne] = previousBody.Replace(
            "corrected.htm",
            "updated.htm",
            StringComparison.Ordinal
        );
        using var handler = new SubmissionsHandler(
            fixtures,
            async (file, token) =>
            {
                if (file != PageOne || entered.Task.IsCompleted)
                    return null;

                entered.SetResult();
                await completePrevious.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(previousBody),
                };
            }
        );
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);

        var previous = sut.GetSubmissionsArchivePage(Cik, PageOne, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        await sut.GetSubmissionsIndex("7654321", timeout.Token);
        var current = await sut.GetSubmissionsArchivePage(Cik, PageOne, timeout.Token);
        completePrevious.SetResult();

        (await previous)[0].PrimaryDocument.Should().Be("corrected.htm");
        current[0].PrimaryDocument.Should().Be("updated.htm");
        (await sut.GetSubmissionsArchivePage(Cik, PageOne, timeout.Token)).Should().Equal(current);
        handler.Requests.Should().Equal(IndexFile, PageOne, otherIndex, IndexFile, PageOne);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetSubmissions_CallerOrHostCancels_WarmReadsHonorCancellation(bool hostStops)
    {
        using var cancellation = new CancellationTokenSource();
        var host = Substitute.For<IHostApplicationLifetime>();
        host.ApplicationStopping.Returns(hostStops ? cancellation.Token : CancellationToken.None);
        using var handler = new SubmissionsHandler(SyntheticPages());
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http, host: host);
        await sut.GetSubmissionsArchivePage(Cik, PageOne);

        cancellation.Cancel();
        var token = hostStops ? CancellationToken.None : cancellation.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.GetSubmissionsIndex(Cik, token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.GetSubmissionsArchivePage(Cik, PageOne, token)
        );
        handler.Requests.Should().Equal(IndexFile, PageOne);
    }

    [Fact]
    public async Task GetSubmissionsArchivePage_CanceledInHttp_CanReadThePageAgain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingResponse = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var handler = new SubmissionsHandler(
            SyntheticPages(),
            async (file, token) =>
            {
                if (file != PageOne || entered.Task.IsCompleted)
                    return null;

                entered.SetResult();
                return await pendingResponse.Task.WaitAsync(token);
            }
        );
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);

        var read = sut.GetSubmissionsArchivePage(Cik, PageOne, cancellation.Token);
        await entered.Task.WaitAsync(timeout.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        var retried = await sut.GetSubmissionsArchivePage(Cik, PageOne, timeout.Token);
        retried[0].AccessionNumber.Should().Be(RecentAccession);
        handler.Requests.Should().Equal(IndexFile, PageOne, PageOne);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task GetSubmissionsArchivePage_SecThrottle_PausesAndRetries(HttpStatusCode status)
    {
        var pause = TimeSpan.FromMilliseconds(50);
        var firstAttemptAt = 0L;
        var retryAt = 0L;
        var notifier = Substitute.For<ISecRateLimitNotifier>();
        using var handler = new SubmissionsHandler(
            SyntheticPages(),
            (file, _) =>
            {
                if (file != PageOne)
                    return Task.FromResult<HttpResponseMessage>(null);
                if (firstAttemptAt != 0)
                {
                    retryAt = Stopwatch.GetTimestamp();
                    return Task.FromResult<HttpResponseMessage>(null);
                }

                firstAttemptAt = Stopwatch.GetTimestamp();
                var response = new HttpResponseMessage(status)
                {
                    Content = new StringContent("Request Rate Threshold Exceeded"),
                };
                response.Headers.RetryAfter = new RetryConditionHeaderValue(pause);
                return Task.FromResult(response);
            }
        );
        using var http = new HttpClient(handler);
        ISecEdgarSubmissionsClient sut = BuildClient(http, notifier);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var rows = await sut.GetSubmissionsArchivePage(Cik, PageOne, timeout.Token);

        rows[0].AccessionNumber.Should().Be(RecentAccession);
        await notifier
            .Received(1)
            .RateLimited(pause, $"https://data.sec.gov/submissions/{PageOne}");
        Stopwatch
            .GetElapsedTime(firstAttemptAt, retryAt)
            .Should()
            .BeGreaterThan(TimeSpan.FromMilliseconds(40));
        handler.Requests.Should().Equal(IndexFile, PageOne, PageOne);
    }

    [Fact]
    public async Task DefaultScopedClient_LegacySyncAndOptInShareCacheAndKeepLegacyRequestBudget()
    {
        using var handler = new SubmissionsHandler(SyntheticPages());
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Configuration())
            .AddScoped(_ => new HttpClient(handler, disposeHandler: false));
        services.AutoWireServicesFrom<SecEdgarClient>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var legacy = scope.ServiceProvider.GetRequiredService<ISecEdgarClient>();

        await legacy.GetCompanyMetadata(Cik);
        var filings = await legacy.GetCompanyFilings(Cik, fromDate: new(2023, 1, 1));

        filings
            .Select(row => row.AccessionNumber)
            .Should()
            .Equal(RecentAccession, HistoricalAccession);
        filings[0].Form.Should().Be("10-K");
        filings[0].PrimaryDocument.Should().Be("recent.htm");
        handler.Requests.Should().Equal(IndexFile, PageOne);

        var optIn = legacy.Should().BeAssignableTo<ISecEdgarSubmissionsClient>().Subject;
        var index = await optIn.GetSubmissionsIndex(Cik);
        var page = await optIn.GetSubmissionsArchivePage(Cik, PageOne);

        index.ArchivePages.Should().HaveCount(3);
        page[0].Form.Should().Be("10-K/A");
        handler.Requests.Should().Equal(IndexFile, PageOne);

        using var otherScope = provider.CreateScope();
        var otherClient = otherScope.ServiceProvider.GetRequiredService<ISecEdgarClient>();
        otherClient.Should().NotBeSameAs(legacy);
    }

    private static SecEdgarClient BuildClient(
        HttpClient http,
        ISecRateLimitNotifier notifier = null,
        IHostApplicationLifetime host = null
    ) => new(http, NullLogger<SecEdgarClient>.Instance, Configuration(), notifier, host);

    private static IConfiguration Configuration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string> { ["Sec:RateLimitPauseSeconds"] = "0" }
            )
            .Build();

    private static Dictionary<string, string> SyntheticPages() =>
        new()
        {
            [IndexFile] = ReadFixture("SyntheticSubmissions", IndexFile),
            [PageOne] = ReadFixture("SyntheticSubmissions", PageOne),
            [PageTwo] = ReadFixture("SyntheticSubmissions", PageTwo),
        };

    private static string ReadFixture(string folder, string filename) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Sec", folder, filename)
        );

    private static JsonObject SliceRecordedColumns(JsonObject columns, Range rows)
    {
        var slice = new JsonObject();
        foreach (var (name, column) in columns)
            slice[name] = new JsonArray(
                column.AsArray().Take(rows).Select(value => value?.DeepClone()).ToArray()
            );

        return slice;
    }

    private static DateOnly? ReadRecordedDate(string value) =>
        value == "" ? null : DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed class SubmissionsHandler(
        Dictionary<string, string> bodies,
        Func<string, CancellationToken, Task<HttpResponseMessage>> intercept = null
    ) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var uri = request.RequestUri;
            uri.GetLeftPart(UriPartial.Authority).Should().Be("https://data.sec.gov");
            uri.PathAndQuery.Should().StartWith("/submissions/");
            var file = uri.PathAndQuery["/submissions/".Length..];
            Requests.Add(file);

            var response = intercept == null ? null : await intercept(file, cancellationToken);
            return response
                ?? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(bodies[file]),
                };
        }
    }
}
