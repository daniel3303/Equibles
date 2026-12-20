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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
        capture.RowsRead.Should().Be(2);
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

    [Fact]
    public async Task CaptureThatCannotBeStored_IsReportedAndTheReadStillReturns()
    {
        var longTicker = new string('T', 65);
        var companies = await Read(
            HttpStatusCode.OK,
            $$"""
            {"fields":["cik","name","ticker","exchange"],"data":[[42,"Alfa","{{longTicker}}","Nasdaq"]]}
            """
        );

        companies.Should().ContainSingle();
        (await DbContext.Set<IdentityCapture>().CountAsync()).Should().Be(0);
        var error = await DbContext.Set<Error>().AsNoTracking().SingleAsync();
        error.Context.Should().Be("SecTickerDirectory.RecordCapture");
    }

    private async Task<List<Equibles.Integrations.Sec.Models.CompanyInfo>> Read(
        HttpStatusCode status,
        string body
    )
    {
        await using var services = new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateNativeDbContext())
            .AddScoped<ErrorRepository>()
            .AddScoped<ErrorManager>()
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var sink = new SecTickerDirectoryCaptureRecorder(
            new IdentityCaptureRecorder(scopes),
            new ErrorReporter(scopes, NullLogger<ErrorReporter>()),
            NullLogger<SecTickerDirectoryCaptureRecorder>()
        );
        var client = new SecEdgarClient(
            new HttpClient(new FixedHandler(status, body)),
            NullLogger<SecEdgarClient>(),
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string> { ["Sec:ContactEmail"] = "test@example.com" }
                )
                .Build(),
            tickerDirectorySink: sink
        );
        return await client.GetActiveCompanies();
    }

    private sealed class FixedHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
