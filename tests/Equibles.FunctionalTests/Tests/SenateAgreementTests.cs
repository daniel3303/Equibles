using Equibles.Congress.HostedService.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Xunit;

namespace Equibles.FunctionalTests.Tests;

// The Senate eFD session in its real Firefox, with every eFD request answered in the browser
// context, so nothing reaches the network.
[Trait("Category", "Functional")]
public class SenateAgreementTests
{
    private const string Origin = "https://efdsearch.senate.gov";

    // Contract: the agreement counts only once eFD redirects to the search page. Akamai can
    // answer the agreement POST with a 200 challenge page that re-submits it by script a
    // moment later; a search sent before that lands is refused for want of the agreement.
    [Fact]
    public async Task EnsureAuthenticated_AgreementBehindAChallengePage_SearchesOnlyOnceAccepted()
    {
        InstallFirefox();
        var site = new FakeEfd();
        await using var session = new PlaywrightSenateBrowserSession(
            NullLogger<PlaywrightSenateBrowserSession>.Instance,
            new OpenGate(),
            new RoutedOpener(site)
        );

        await session.EnsureAuthenticated(CancellationToken.None);
        var search = await session.Fetch(
            Origin + "/search/report/data/",
            new Dictionary<string, string> { ["start"] = "0", ["length"] = "5" },
            CancellationToken.None
        );

        site.AgreementPosts.Should().Be(2);
        search.Status.Should().Be(200);
    }

    // Contract: an agreement eFD never accepts is a denial like its 403 on the home page, so
    // SenateAccessGate holds both Senate lanes for a day instead of each retrying every cycle.
    [Fact]
    public async Task EnsureAuthenticated_AgreementNeverAccepted_ThrowsObservedDenial()
    {
        InstallFirefox();
        var site = new FakeEfd(acceptsAgreement: false);
        await using var session = new PlaywrightSenateBrowserSession(
            NullLogger<PlaywrightSenateBrowserSession>.Instance,
            new OpenGate(),
            new RoutedOpener(site)
        )
        {
            AgreementTimeoutMs = 1_000,
        };

        var act = () => session.EnsureAuthenticated(CancellationToken.None);

        var denial = (await act.Should().ThrowAsync<SenateAccessDeniedException>()).Which;
        denial.Observed.Should().BeTrue();
        denial.Message.Should().Contain("did not accept the prohibition agreement");
        denial.InnerException.Should().BeAssignableTo<TimeoutException>();
        site.AgreementPosts.Should().Be(1);
    }

    // Contract: the prohibition agreement runs inside ISenateBrowserContextOpener.Open, so a
    // routing opener whose first route serves 200 on the home page yet holds the agreement POST
    // closes that context and fails over to the next route.
    [Fact]
    public async Task EnsureAuthenticated_AgreementHeldOnFirstRoute_FailsOverToNextRouteAndSearches()
    {
        InstallFirefox();
        var heldRoute = new FakeEfd(acceptsAgreement: false);
        var workingRoute = new FakeEfd(acceptsAgreement: true);
        var opener = new FailoverOpener(heldRoute, workingRoute);
        await using var session = new PlaywrightSenateBrowserSession(
            NullLogger<PlaywrightSenateBrowserSession>.Instance,
            new OpenGate(),
            opener
        )
        {
            AgreementTimeoutMs = 3_000,
        };

        await session.EnsureAuthenticated(CancellationToken.None);
        var search = await session.Fetch(
            Origin + "/search/report/data/",
            new Dictionary<string, string> { ["start"] = "0", ["length"] = "5" },
            CancellationToken.None
        );

        heldRoute.AgreementPosts.Should().Be(1);
        workingRoute.AgreementPosts.Should().Be(2);
        opener.FirstRouteContextClosed.Should().BeTrue();
        search.Status.Should().Be(200);
    }

    private static void InstallFirefox()
    {
        // Idempotent; the session launches Firefox itself.
        Microsoft.Playwright.Program.Main(["install", "firefox"]).Should().Be(0);
    }

    private sealed class FakeEfd(bool acceptsAgreement = true)
    {
        private const string Home = """
            <html><head><title>eFD: Home</title></head><body>
            <form method="post" action="/search/home/">
            <input type="checkbox" id="agree_statement" name="prohibition_agreement" value="1"
                onchange="this.form.submit()">
            </form></body></html>
            """;

        // Akamai Bot Manager's interstitial, shortened: it re-posts the form once its script ran.
        private const string Challenge = """
            <html><head><title>Loading https://efdsearch.senate.gov/search/home/</title></head><body>
            <form id="retry" method="post" action="/search/home/">
            <input type="hidden" name="prohibition_agreement" value="1"></form>
            <script>setTimeout(() => document.getElementById('retry').submit(), 500);</script>
            </body></html>
            """;

        // Akamai holding the agreement: the POST is answered, but nothing ever redirects.
        private const string Held = """
            <html><head><title>Loading https://efdsearch.senate.gov/search/home/</title></head><body>
            </body></html>
            """;

        private const string Accepted = """
            <html><head><title>eFD: Home</title></head><body>
            <script>location.replace('/search/');</script>
            </body></html>
            """;

        private bool _agreed;

        public int AgreementPosts { get; private set; }

        public Task Answer(IRoute route)
        {
            var request = route.Request;
            var path = new Uri(request.Url).AbsolutePath;
            if (path == "/search/home/" && request.Method == "POST")
            {
                if (!acceptsAgreement)
                {
                    AgreementPosts++;
                    return Html(route, Held);
                }
                if (++AgreementPosts == 1)
                    return Html(route, Challenge);
                _agreed = true;
                // eFD redirects with a 302, but Firefox sends a fulfilled redirect's follow-up
                // request past the route to the real site; landing on the search page by script
                // keeps every request in the fake.
                return Html(route, Accepted);
            }
            if (path == "/search/home/")
                return Html(route, Home);
            if (path == "/search/")
                return Html(
                    route,
                    "<html><head><title>eFD: Search</title></head><body>Search</body></html>"
                );
            if (path == "/search/report/data/")
                return _agreed
                    ? route.FulfillAsync(
                        new RouteFulfillOptions
                        {
                            Status = 200,
                            ContentType = "application/json",
                            Body = """{"recordsTotal": 0, "data": []}""",
                        }
                    )
                    : route.FulfillAsync(
                        new RouteFulfillOptions
                        {
                            Status = 403,
                            Body = "Prohibition agreement required to search report data.",
                        }
                    );
            return route.FulfillAsync(new RouteFulfillOptions { Status = 404 });
        }

        private static Task Html(IRoute route, string body) =>
            route.FulfillAsync(
                new RouteFulfillOptions
                {
                    Status = 200,
                    ContentType = "text/html",
                    Body = body,
                }
            );
    }

    private sealed class RoutedOpener(FakeEfd site) : ISenateBrowserContextOpener
    {
        public async Task<SenateBrowserContext> Open(
            IBrowser browser,
            string homeUrl,
            Func<IBrowserContext, Task<IResponse>> loadHome
        )
        {
            var context = await browser.NewContextAsync();
            try
            {
                await context.RouteAsync(Origin + "/**", site.Answer);
                var home = await loadHome(context);
                return new SenateBrowserContext(home, () => new ValueTask(context.CloseAsync()));
            }
            catch
            {
                await context.CloseAsync();
                throw;
            }
        }
    }

    private sealed class FailoverOpener(params FakeEfd[] routes) : ISenateBrowserContextOpener
    {
        public bool FirstRouteContextClosed { get; private set; }

        public async Task<SenateBrowserContext> Open(
            IBrowser browser,
            string homeUrl,
            Func<IBrowserContext, Task<IResponse>> loadHome
        )
        {
            SenateAccessDeniedException lastDenial = null;
            for (var i = 0; i < routes.Length; i++)
            {
                var context = await browser.NewContextAsync();
                if (i == 0)
                    context.Close += (_, _) => FirstRouteContextClosed = true;
                try
                {
                    await context.RouteAsync(Origin + "/**", routes[i].Answer);
                    var home = await loadHome(context);
                    return new SenateBrowserContext(
                        home,
                        () => new ValueTask(context.CloseAsync())
                    );
                }
                catch (SenateAccessDeniedException ex) when (ex.Observed)
                {
                    lastDenial = ex;
                    await context.CloseAsync();
                }
                catch
                {
                    await context.CloseAsync();
                    throw;
                }
            }
            throw lastDenial;
        }
    }

    private sealed class OpenGate() : SenateAccessGate(null, null)
    {
        public override Task ThrowIfHeld(CancellationToken ct) => Task.CompletedTask;
    }
}
