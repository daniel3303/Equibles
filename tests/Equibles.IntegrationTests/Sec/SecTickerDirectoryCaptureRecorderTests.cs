using System.Net;
using Equibles.CommonStocks.BusinessLogic.IdentityEvidence;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Integrations.Sec;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

/// <summary>The directory read end to end: the client's own read, its capture, and the stored rows.</summary>
[Collection(ParadeDbCollection.Name)]
public class SecTickerDirectoryCaptureRecorderTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Directory = """
        {"fields":["cik","name","ticker","exchange"],
         "data":[[42,"Alfa Inc.","ALFA","Nasdaq"],[43,"Beta Corp","BETA",null]]}
        """;

    [Fact]
    public async Task DirectoryRead_StoresEveryRowAsStatedAndNoneAsQualifying()
    {
        var companies = await Read(HttpStatusCode.OK, Directory);

        companies.Should().ContainSingle();
        var capture = await DbContext.Set<IdentityCapture>().AsNoTracking().SingleAsync();
        capture.FeedKey.Should().Be(SecTickerDirectoryCaptureRecorder.FeedKey);
        capture.SubjectKey.Should().Be("company_tickers_exchange.json");
        capture.Outcome.Should().Be(IdentityCaptureOutcome.Accepted);
        capture.StatedEffectiveOn.Should().BeNull("the file states no date");
        capture.AvailabilityBasis.Should().Be(IdentityAvailabilityBasis.NotDemonstrated);
        (capture.RowsRead, capture.RowsUnusable, capture.RowsKept).Should().Be((2, 0, 2));
        capture.RequestsSent.Should().Be(1);
        capture.LastRequestSentAt.Should().BeOnOrAfter(capture.RequestedAt);
        capture.CapturedAt.Should().BeOnOrAfter(capture.LastRequestSentAt!.Value);
        var rows = await DbContext.Set<IdentityObservation>().AsNoTracking().ToListAsync();
        rows.Select(row => (row.Cik, row.Name, row.Symbol, row.Venue))
            .Should()
            .BeEquivalentTo([
                ("42", "Alfa Inc.", "ALFA", "Nasdaq"),
                ("43", "Beta Corp", "BETA", null),
            ]);
        rows.Should()
            .OnlyContain(row => row.Standing == IdentityEvidenceStanding.SecurityTypeNotStated);
    }

    [Theory]
    [InlineData(
        HttpStatusCode.NotFound,
        "",
        IdentityCaptureOutcome.DownloadFailed,
        "http-404",
        false
    )]
    [InlineData(
        HttpStatusCode.OK,
        "<html>not json",
        IdentityCaptureOutcome.Refused,
        "invalid-content",
        true
    )]
    [InlineData(
        HttpStatusCode.OK,
        """{"fields":["cik","name","symbol"],"data":[[1,"A","B"]]}""",
        IdentityCaptureOutcome.Refused,
        "layout-changed",
        true
    )]
    [InlineData(
        HttpStatusCode.OK,
        """{"fields":["cik","name","ticker","exchange"],"rows":[[1,"A","B","NYSE"]]}""",
        IdentityCaptureOutcome.Refused,
        "layout-changed",
        true
    )]
    [InlineData(
        HttpStatusCode.OK,
        """{"fields":["cik","name","ticker","exchange"],"data":[[1,"A","","NYSE"],[null,"B","C","NYSE"]]}""",
        IdentityCaptureOutcome.Refused,
        "layout-changed",
        true
    )]
    [InlineData(
        HttpStatusCode.OK,
        """{"fields":["cik","name","ticker","exchange"],"data":[]}""",
        IdentityCaptureOutcome.Empty,
        null,
        true
    )]
    public async Task ReadThatIsNoEvidence_IsStoredWithItsReason(
        HttpStatusCode status,
        string body,
        IdentityCaptureOutcome outcome,
        string code,
        bool hashed
    )
    {
        // The caller's own handling of these is pinned by the SecEdgarClient tests.
        await Record.ExceptionAsync(() => Read(status, body));

        var capture = await DbContext.Set<IdentityCapture>().AsNoTracking().SingleAsync();
        capture.Outcome.Should().Be(outcome);
        capture.FailureCode.Should().Be(code);
        capture.ObservationSetId.Should().BeNull();
        (capture.Sha256 != null).Should().Be(hashed);
    }

    [Theory]
    [InlineData("TTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTT", "Alfa")]
    [InlineData("ALFA", "Al\\u0000fa")]
    public async Task RowNoColumnCanHold_IsStoredAsRefusedReportedAndTheReadStillReturns(
        string ticker,
        string name
    )
    {
        var companies = await Read(
            HttpStatusCode.OK,
            $$"""
            {"fields":["cik","name","ticker","exchange"],"data":[[42,"{{name}}","{{ticker}}","Nasdaq"]]}
            """
        );

        companies.Should().ContainSingle();
        var capture = await DbContext.Set<IdentityCapture>().AsNoTracking().SingleAsync();
        capture.Outcome.Should().Be(IdentityCaptureOutcome.Refused);
        capture.FailureCode.Should().Be("not-storable");
        capture.Sha256.Should().NotBeNull();
        capture.RowsRead.Should().Be(1);
        await ShouldBeReported();
    }

    [Fact]
    public async Task PartialRead_IsAcceptedAndCountsItsUnusableRows()
    {
        await Read(
            HttpStatusCode.OK,
            """{"fields":["cik","name","ticker","exchange"],"data":[[1,"A","A","NYSE"],[1,"A","A","NYSE"],[2,"B","",null]]}"""
        );

        var capture = await DbContext.Set<IdentityCapture>().AsNoTracking().SingleAsync();
        capture.Outcome.Should().Be(IdentityCaptureOutcome.Accepted);
        (capture.RowsRead, capture.RowsUnusable, capture.RowsKept).Should().Be((3, 1, 1));
    }

    [Fact]
    public async Task ReadAnsweredAfterARetry_IsOneAcceptedCapture()
    {
        var responses = new Queue<HttpStatusCode>([
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.OK,
        ]);

        await Read(() => Answer(responses.Dequeue(), Directory));

        var capture = await DbContext.Set<IdentityCapture>().AsNoTracking().SingleAsync();
        capture.Outcome.Should().Be(IdentityCaptureOutcome.Accepted);
        capture.RequestsSent.Should().Be(2);
    }

    [Fact]
    public async Task HostShutdownDuringABackoff_IsAbandonedAndNoFailureOfTheSource()
    {
        using var stopping = new CancellationTokenSource();

        var thrown = await Record.ExceptionAsync(() =>
            Read(
                () =>
                {
                    stopping.Cancel();
                    return Answer(HttpStatusCode.ServiceUnavailable, "");
                },
                stopping: stopping.Token
            )
        );

        thrown.Should().BeAssignableTo<OperationCanceledException>();
        var capture = await DbContext.Set<IdentityCapture>().AsNoTracking().SingleAsync();
        capture.Outcome.Should().Be(IdentityCaptureOutcome.Abandoned);
        capture.FailureCode.Should().Be("cancelled");
        capture.ObservationSetId.Should().BeNull();
    }

    [Fact]
    public async Task StoreThatIsCancelled_IsReportedAndTheReadStillReturns()
    {
        var companies = await Read(
            () => Answer(HttpStatusCode.OK, Directory),
            new FailingStore(new OperationCanceledException("store"))
        );

        companies.Should().ContainSingle();
        (await DbContext.Set<IdentityCapture>().CountAsync()).Should().Be(0);
        await ShouldBeReported();
    }

    [Fact]
    public async Task StoreThatIsCancelledOnAFailedRead_LeavesTheReadsOwnException()
    {
        var thrown = await Record.ExceptionAsync(() =>
            Read(
                () => Answer(HttpStatusCode.NotFound, ""),
                new FailingStore(new OperationCanceledException("store"))
            )
        );

        thrown.Should().BeOfType<HttpRequestException>();
        await ShouldBeReported();
    }

    [Fact]
    public async Task StoreThatFails_IsReportedAndTheReadStillReturns()
    {
        var companies = await Read(
            () => Answer(HttpStatusCode.OK, Directory),
            new FailingStore(new InvalidOperationException("store"))
        );

        companies.Should().ContainSingle();
        await ShouldBeReported();
    }

    private async Task ShouldBeReported()
    {
        var error = await DbContext.Set<Error>().AsNoTracking().SingleAsync();
        error.Context.Should().Be("SecTickerDirectory.RecordCapture");
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private Task<List<Equibles.Integrations.Sec.Models.CompanyInfo>> Read(
        HttpStatusCode status,
        string body
    ) => Read(() => Answer(status, body));

    private async Task<List<Equibles.Integrations.Sec.Models.CompanyInfo>> Read(
        Func<HttpResponseMessage> respond,
        IInterceptor interceptor = null,
        CancellationToken stopping = default
    )
    {
        await using var services = new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ =>
                Fixture.CreateDbContext(
                    options =>
                        options.AddInterceptors(interceptor == null ? [] : new[] { interceptor }),
                    includeLegacyMappings: false
                )
            )
            .AddScoped<ErrorRepository>()
            .AddScoped<ErrorManager>()
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var sink = new SecTickerDirectoryCaptureRecorder(
            new IdentityCaptureRecorder(scopes),
            new ErrorReporter(scopes, NullLogger<ErrorReporter>()),
            NullLogger<SecTickerDirectoryCaptureRecorder>()
        );
        var host = Substitute.For<IHostApplicationLifetime>();
        host.ApplicationStopping.Returns(stopping);
        var client = new SecEdgarClient(
            new HttpClient(new Handler(respond)),
            NullLogger<SecEdgarClient>(),
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["Sec:ContactEmail"] = "test@example.com",
                        ["Sec:RateLimitPauseSeconds"] = "0",
                    }
                )
                .Build(),
            hostLifetime: host,
            tickerDirectorySink: sink
        );
        return await client.GetActiveCompanies();
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(respond());
    }

    // Fails the save of a capture only, so the error inbox shares the database and still works.
    private sealed class FailingStore(Exception failure) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) =>
            eventData.Context!.ChangeTracker.Entries<IdentityCapture>().Any()
                ? throw failure
                : ValueTask.FromResult(result);
    }
}
