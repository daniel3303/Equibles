using System.Net;
using System.Security.Cryptography;
using System.Text;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Every read of the ticker directory reaches the capture sink, whichever entry point made it and
/// however it ended: a read left out would later look like a day nobody tried.
/// </summary>
public class SecEdgarClientTickerDirectoryCaptureTests
{
    private const string Directory = """
        {"fields":["cik","name","ticker","exchange"],
         "data":[[42,"Alfa Inc.","ALFA","Nasdaq"],[43,"Beta Corp","BETA",null],[44,"No ticker","",null]]}
        """;

    private readonly RecordingSink _sink = new();

    [Fact]
    public async Task GetActiveCompanies_OffersTheFileAsSent()
    {
        var before = DateTime.UtcNow;
        await Client(() => Ok(Directory)).GetActiveCompanies();

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Url.AbsolutePath.Should().EndWith("/company_tickers_exchange.json");
        capture.RequestedAt.Should().BeOnOrAfter(before);
        capture.CompletedAt.Should().BeOnOrAfter(capture.RequestedAt);
        capture
            .Sha256.Should()
            .Be(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Directory))));
        capture.LastModified.Should().Be("Fri, 18 Dec 2026 21:00:00 GMT");
        capture.ETag.Should().Be("W/\"1a2b\"");
        capture.Failure.Should().BeNull();
        capture.RowsRead.Should().Be(3);
        capture
            .Rows.Should()
            .Equal(
                new SecTickerDirectoryRow("42", "Alfa Inc.", "ALFA", "Nasdaq"),
                new SecTickerDirectoryRow("43", "Beta Corp", "BETA", null)
            );
    }

    [Fact]
    public async Task GetUnlistedTickerRegistrants_OffersItsReadToo()
    {
        await Client(() => Ok(Directory)).GetUnlistedTickerRegistrants();

        _sink.Captures.Should().ContainSingle().Which.Rows.Should().HaveCount(2);
    }

    [Fact]
    public async Task FailureAfterRetries_OffersOneCaptureWithTheCallersException()
    {
        var calls = 0;
        var client = Client(() =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });

        var thrown = await Record.ExceptionAsync(client.GetUnlistedTickerRegistrants);

        calls.Should().BeGreaterThan(1);
        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Failure.Should().BeSameAs(thrown).And.BeOfType<HttpRequestException>();
        capture.Sha256.Should().BeNull();
        capture.Rows.Should().BeNull();
        capture.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task UnparseableBody_OffersItsHashAndTheFailure()
    {
        var thrown = await Record.ExceptionAsync(
            Client(() => Ok("<html>blocked")).GetUnlistedTickerRegistrants
        );

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Failure.Should().NotBeNull().And.BeSameAs(thrown);
        capture.Sha256.Should().NotBeNull();
        capture.Rows.Should().BeNull();
    }

    [Fact]
    public async Task ChangedColumns_OfferNoRows()
    {
        await Record.ExceptionAsync(
            Client(() =>
                Ok("""{"fields":["cik","name","symbol"],"data":[[1,"A","B"]]}""")
            ).GetActiveCompanies
        );

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Rows.Should().BeNull();
        capture.Failure.Should().BeNull();
        capture.RowsRead.Should().Be(1);
    }

    private SecEdgarClient Client(Func<HttpResponseMessage> respond) =>
        new(
            new HttpClient(new Handler(respond)),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["Sec:ContactEmail"] = "test@example.com",
                        ["Sec:RateLimitPauseSeconds"] = "0",
                    }
                )
                .Build(),
            tickerDirectorySink: _sink
        );

    private static HttpResponseMessage Ok(string body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body),
        };
        response.Headers.TryAddWithoutValidation("ETag", "W/\"1a2b\"");
        response.Content.Headers.TryAddWithoutValidation(
            "Last-Modified",
            "Fri, 18 Dec 2026 21:00:00 GMT"
        );
        return response;
    }

    private sealed class RecordingSink : ISecTickerDirectoryCaptureSink
    {
        public List<SecTickerDirectoryCapture> Captures { get; } = [];

        public Task Captured(SecTickerDirectoryCapture capture)
        {
            Captures.Add(capture);
            return Task.CompletedTask;
        }
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(respond());
    }
}
