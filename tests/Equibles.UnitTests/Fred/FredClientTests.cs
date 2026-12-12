using System.Net;
using System.Text;
using Equibles.Integrations.Fred;
using Equibles.Integrations.Fred.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.Fred;

public class FredClientTests
{
    [Fact]
    public void IsConfigured_EmptyApiKey_ReturnsFalse()
    {
        // FRED's API requires every request to carry `api_key={key}` in the query string —
        // missing or empty keys are rejected with HTTP 400 by api.stlouisfed.org. FredClient.IsConfigured
        // is the gate that FredScraperWorker.ValidateConfiguration consults: a `false` here
        // exits the worker cleanly with a "FRED__ApiKey not configured" warning, while a
        // `true` here lets the worker proceed into the rate-limited request loop where every
        // call will 400 and burn the operator's FRED rate-limit budget.
        //
        // The risk this test pins: a refactor that drops the IsNullOrEmpty check (returning
        // true on a non-null but empty key), or that negates the condition by mistake, would
        // let a misconfigured environment slip past ValidateConfiguration into a hot retry
        // loop. The existing FredScraperWorker test stubs IFredClient.IsConfigured directly
        // — it would pass even if the production property's logic were inverted. This test
        // exercises the real property against the realistic mis-config scenario (operator
        // set the env var but to an empty string instead of unsetting it).
        var options = Options.Create(new FredOptions { ApiKey = "" });
        var sut = new FredClient(new HttpClient(), NullLogger<FredClient>.Instance, options);

        sut.IsConfigured.Should().BeFalse();
    }

    [Fact]
    public void IsConfigured_NonEmptyApiKey_ReturnsTrue()
    {
        // Sibling to the false-case pin above. The risk this pin catches is asymmetric
        // and unreachable from the empty-key sibling alone: a regression that hard-codes
        // `IsConfigured => false` (e.g. a defensive default added during a refactor, or
        // an accidental constant from a copy-paste) passes the empty-key test and only
        // shows up here. Without this pin, an "always-false" regression would silently
        // disable the entire FRED scraper in production — FredScraperWorker.ValidateConfiguration
        // would loop log "FRED__ApiKey not configured" forever, and economic-indicator
        // data would stop flowing without any CI signal.
        //
        // The pair (empty → false, non-empty → true) is what distinguishes a working
        // `!string.IsNullOrEmpty(ApiKey)` from BOTH inversion (`string.IsNullOrEmpty`,
        // caught by the false sibling) AND constant-return regressions (caught only
        // here). Pick a realistic API-key-shaped value rather than just "x" so a
        // future refactor that adds key-format validation (length, charset) won't
        // silently invalidate this pin without a clear failure mode.
        var options = Options.Create(
            new FredOptions { ApiKey = "abcdef0123456789abcdef0123456789" }
        );
        var sut = new FredClient(new HttpClient(), NullLogger<FredClient>.Instance, options);

        sut.IsConfigured.Should().BeTrue();
    }

    // Recorded from fred/series?series_id=PAYEMS on 2026-12-12: FRED sent this body with
    // Last-Modified: Fri, 04 Dec 2026 13:50:38 GMT, and a bodiless 304 when asked
    // If-Modified-Since that time or later.
    private static readonly string PayemsSeries = File.ReadAllText(
        Path.Combine(
            AppContext.BaseDirectory,
            "Fred",
            "Fixtures",
            "fred-series-payems-2026-12-12.json"
        )
    );

    private static readonly DateTimeOffset PayemsLastModified = new(
        2026,
        12,
        4,
        13,
        50,
        38,
        TimeSpan.Zero
    );

    [Fact]
    public async Task GetSeriesModification_NotModified_ReturnsUnchangedWithoutReadingTheBody()
    {
        // A body that would fail as JSON and trip the outage check if it were read.
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified)
        {
            Content = new StringContent("<html>not read</html>", Encoding.UTF8, "text/html"),
        });
        var sut = NewClient(handler);

        var result = await sut.GetSeriesModification("PAYEMS", PayemsLastModified);

        result.Modified.Should().BeFalse();
        result.LastModified.Should().BeNull();
        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Headers.IfModifiedSince.Should().Be(PayemsLastModified);
        handler.Requests[0].RequestUri!.Query.Should().Contain("series_id=PAYEMS");
    }

    [Fact]
    public async Task GetSeriesModification_Changed_ReadsLastModifiedHeader()
    {
        var handler = new StubHandler(_ => SeriesResponse(PayemsLastModified));
        var sut = NewClient(handler);

        var result = await sut.GetSeriesModification(
            "PAYEMS",
            new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero)
        );

        result.Modified.Should().BeTrue();
        result.LastModified.Should().Be(PayemsLastModified);
    }

    [Fact]
    public async Task GetSeriesModification_ChangedWithoutLastModifiedHeader_ReadsTheBodysLastUpdated()
    {
        // The body states 2026-12-04 07:50:38-06, the same instant as the header.
        var handler = new StubHandler(_ => SeriesResponse(lastModified: null));
        var sut = NewClient(handler);

        var result = await sut.GetSeriesModification("PAYEMS", ifModifiedSince: null);

        result.Modified.Should().BeTrue();
        result.LastModified.Should().Be(PayemsLastModified);
        handler.Requests[0].Headers.IfModifiedSince.Should().BeNull();
    }

    [Fact]
    public async Task GetSeriesModification_OutagePage_ThrowsFredUnavailable()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>maintenance</html>", Encoding.UTF8, "text/html"),
        });
        var sut = NewClient(handler);

        var act = () => sut.GetSeriesModification("PAYEMS", PayemsLastModified);

        await act.Should().ThrowAsync<FredUnavailableException>();
    }

    private static HttpResponseMessage SeriesResponse(DateTimeOffset? lastModified)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(PayemsSeries, Encoding.UTF8, "application/json"),
        };
        response.Content.Headers.LastModified = lastModified;
        return response;
    }

    private static FredClient NewClient(HttpMessageHandler handler) =>
        new(
            new HttpClient(handler),
            NullLogger<FredClient>.Instance,
            Options.Create(new FredOptions { ApiKey = "abcdef0123456789abcdef0123456789" })
        );

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
            _respond = respond;

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request);
            return Task.FromResult(_respond(request));
        }
    }
}
