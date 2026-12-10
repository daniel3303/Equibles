using System.Text.Json;
using Equibles.Core.AutoWiring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Equibles.Congress.HostedService.Services;

/// <summary>
/// Playwright/Firefox implementation of <see cref="ISenateBrowserSession"/>.
/// This is the only Senate code that touches a real browser; the testable
/// retry/pagination/parsing logic lives in <see cref="SenateDisclosureClient"/>.
/// </summary>
[Service(ServiceLifetime.Scoped, typeof(ISenateBrowserSession))]
public class PlaywrightSenateBrowserSession : ISenateBrowserSession
{
    private const string BaseUrl = "https://efdsearch.senate.gov";
    private const string HomeUrl = BaseUrl + "/search/home/";
    private const string SearchPath = "/search/";
    private const int BrowserFetchTimeoutMs = 30_000;

    private readonly ILogger<PlaywrightSenateBrowserSession> _logger;
    private readonly SenateAccessGate _accessGate;
    private readonly ISenateBrowserContextOpener _contextOpener;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private IPlaywright _playwright;
    private IBrowser _browser;
    private SenateBrowserContext _context;
    private IPage _page;
    private bool _authenticated;

    // How long eFD may take to accept the prohibition agreement; tests shorten it.
    internal int AgreementTimeoutMs { get; init; } = BrowserFetchTimeoutMs;

    // JavaScript executed in the browser context to make HTTP requests.
    // Reuses the browser's TLS fingerprint and session cookies to bypass Akamai bot detection.
    // For POST requests, extracts the CSRF token from cookies and includes it in headers and form data.
    private const string BrowserFetchScript = """
        async ({url, formFields}) => {
            const controller = new AbortController();
            const timeoutId = setTimeout(() => controller.abort(), 30000);
            try {
                const options = { signal: controller.signal };
                if (formFields) {
                    const csrfToken = document.cookie.split(';')
                        .map(c => c.trim())
                        .find(c => c.startsWith('csrftoken='))
                        ?.split('=')[1] ?? '';
                    formFields['csrftoken'] = csrfToken;
                    options.method = 'POST';
                    options.headers = {
                        'Content-Type': 'application/x-www-form-urlencoded',
                        'X-CSRFToken': csrfToken,
                        'Referer': location.origin + '/search/',
                    };
                    options.body = new URLSearchParams(formFields).toString();
                }
                const resp = await fetch(url, options);
                return { status: resp.status, body: await resp.text() };
            } finally {
                clearTimeout(timeoutId);
            }
        }
        """;

    public PlaywrightSenateBrowserSession(
        ILogger<PlaywrightSenateBrowserSession> logger,
        SenateAccessGate accessGate,
        ISenateBrowserContextOpener contextOpener
    )
    {
        _logger = logger;
        _accessGate = accessGate;
        _contextOpener = contextOpener;
    }

    public async Task EnsureAuthenticated(CancellationToken ct)
    {
        if (_authenticated)
            return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_authenticated)
                return;

            await _accessGate.ThrowIfHeld(ct);

            _playwright = await Playwright.CreateAsync();
            _browser = await _playwright.Firefox.LaunchAsync(
                new BrowserTypeLaunchOptions { Headless = true }
            );

            _logger.LogDebug("Navigating to Senate eFD via Playwright Firefox");

            _context = await _contextOpener.Open(_browser, HomeUrl, LoadHome);
            var response = _context.Home;

            // Akamai's geo and bot block answers the home page with 403 Access Denied.
            if (response?.Status == 403)
                throw new SenateAccessDeniedException(
                    "Senate eFD denied access: the home page returned HTTP 403",
                    observed: true
                );
            if (response?.Status != 200)
                throw new HttpRequestException(
                    $"Senate eFD home page returned HTTP {response?.Status}"
                );

            _page = response.Frame.Page;

            // Accept the prohibition agreement disclaimer. Ticking the box submits the
            // agreement form by script (the page has no submit button), and eFD accepts it
            // only by redirecting to the search page: Akamai may first answer the POST with
            // a 200 challenge page that re-submits by script, and a search sent before the
            // redirect lands is refused for want of the agreement. A page that never gets there
            // is a denial.
            var checkbox = _page.Locator("#agree_statement");
            if (await checkbox.IsVisibleAsync())
            {
                await checkbox.CheckAsync();
                try
                {
                    await _page.WaitForURLAsync(
                        url => new Uri(url).AbsolutePath == SearchPath,
                        new PageWaitForURLOptions
                        {
                            WaitUntil = WaitUntilState.NetworkIdle,
                            Timeout = AgreementTimeoutMs,
                        }
                    );
                }
                catch (TimeoutException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (TimeoutException ex)
                {
                    // Akamai holding the agreement POST is the same block as its 403 on the home
                    // page, so it trips SenateAccessGate: one error a day instead of one per lane
                    // per cycle.
                    throw new SenateAccessDeniedException(
                        $"Senate eFD did not accept the prohibition agreement; the page stayed on {_page.Url}",
                        observed: true,
                        ex
                    );
                }
            }

            _authenticated = true;
            _logger.LogDebug("Senate eFD disclaimer accepted via Playwright Firefox");
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static async Task<IResponse> LoadHome(IBrowserContext context)
    {
        context.SetDefaultTimeout(BrowserFetchTimeoutMs);
        var page = await context.NewPageAsync();
        return await page.GotoAsync(
            HomeUrl,
            new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 30_000 }
        );
    }

    public async Task<SenateFetchResult> Fetch(
        string url,
        Dictionary<string, string> formFields,
        CancellationToken ct
    )
    {
        JsonElement result;
        try
        {
            result = await _page.EvaluateAsync<JsonElement>(
                BrowserFetchScript,
                new { url, formFields }
            );
        }
        catch (PlaywrightException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (PlaywrightException ex)
        {
            throw new SenateBrowserException($"Browser fetch failed for {url}", ex);
        }

        return new SenateFetchResult
        {
            Status = result.GetProperty("status").GetInt32(),
            Body = result.GetProperty("body").GetString(),
        };
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        _page = null;
        if (_context != null)
        {
            await _context.DisposeAsync();
            _context = null;
        }

        try
        {
            if (_browser != null)
            {
                await _browser.CloseAsync();
                _browser = null;
            }
        }
        catch (PlaywrightException)
        {
            _browser = null;
        }

        _playwright?.Dispose();
        _playwright = null;
        _initLock.Dispose();
    }
}
