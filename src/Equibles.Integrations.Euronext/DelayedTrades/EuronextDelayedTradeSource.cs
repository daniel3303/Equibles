using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Equibles.Integrations.Common.Retry;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.Integrations.Euronext.DelayedTrades;

// The post-trade files Euronext publishes per location under MiFIR article 13; one zip per file, session and window.
public class EuronextDelayedTradeSource(HttpClient httpClient) : IDelayedTradeSource
{
    public const string Origin = "https://marketdata.euronext.com";
    public const int MaxZipBytes = 32 * 1024 * 1024;
    private const int MaxRetries = 3;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    // The longest a funds file may hold up its market's read, retries included: the control loop polls every market
    // in turn, so a hung or failing companion must cost a bounded wait, never the equities file's own timeouts.
    public TimeSpan CompanionFetchBudget { get; init; } = TimeSpan.FromSeconds(60);

    public string SourceKey => EuronextDelayedTradeTerms.SourceKey;
    public DelayedTradeAttribution Attribution => EuronextDelayedTradeTerms.Attribution;

    public static Uri FileUrl(
        string locationCode,
        DelayedTradeWindow window,
        EuronextTradesFileKind kind = EuronextTradesFileKind.Equities
    )
    {
        if (
            string.IsNullOrWhiteSpace(locationCode)
            || locationCode.Length > 8
            || !locationCode.All(char.IsAsciiLetterUpper)
        )
            throw new ArgumentException("A Euronext location code is a short upper-case token.");
        var segment = window switch
        {
            DelayedTradeWindow.CurrentSession => "CURRENT_TRADING_DAY",
            DelayedTradeWindow.PreviousSession => "PREVIOUS_TRADING_DAY",
            _ => throw new ArgumentOutOfRangeException(nameof(window)),
        };
        var type = kind switch
        {
            EuronextTradesFileKind.Equities => "EQUITIES",
            EuronextTradesFileKind.Funds => "ETFS_FUNDS",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return new Uri(
            $"{Origin}/data-reporting-service/trades-file/download/{type}/{segment}/{locationCode}"
        );
    }

    // A location's funds file is read only where its product list is: a fund or note becomes a listing through that
    // list alone, so elsewhere the file could match nothing.
    public static bool ReadsFunds(string locationCode) =>
        EuronextMarket.ByTradesLocation(locationCode)?.ListsProducts == true;

    public async Task<DelayedTradeFile> Fetch(
        string locationCode,
        DelayedTradeWindow window,
        CancellationToken cancellationToken
    )
    {
        var equities = await FetchFile(
            locationCode,
            window,
            EuronextTradesFileKind.Equities,
            cancellationToken
        );
        // No equities file is no session, so the funds file is asked for only beside a served one; the venue answers
        // an empty file as missing, so a funds file it does not serve then is a session in which no fund traded.
        if (equities.Outcome != DelayedTradeFetchOutcome.Served || !ReadsFunds(locationCode))
            return equities;
        return equities with
        {
            Companions = [await FetchCompanion(locationCode, window, cancellationToken)],
        };
    }

    // The funds file in its own try and time budget: a refusal, a server error past the retries, an answer off the
    // origin or a hang is carried as unread, so the shares of the session are still read.
    private async Task<DelayedTradeFile> FetchCompanion(
        string locationCode,
        DelayedTradeWindow window,
        CancellationToken cancellationToken
    )
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(CompanionFetchBudget);
        try
        {
            return await FetchFile(
                locationCode,
                window,
                EuronextTradesFileKind.Funds,
                budget.Token
            );
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var url = FileUrl(locationCode, window, EuronextTradesFileKind.Funds).ToString();
            return new DelayedTradeFile(
                SourceKey,
                locationCode,
                window,
                DelayedTradeFetchOutcome.Unreadable,
                url,
                EuronextDelayedTradeTerms.TermsUrl,
                null,
                0,
                DateTime.UtcNow,
                null
            )
            {
                Failure = budget.IsCancellationRequested
                    ? new TimeoutException(
                        $"Euronext funds file {url} was not read within {CompanionFetchBudget.TotalSeconds:0} s.",
                        exception
                    )
                    : exception,
            };
        }
    }

    private async Task<DelayedTradeFile> FetchFile(
        string locationCode,
        DelayedTradeWindow window,
        EuronextTradesFileKind kind,
        CancellationToken cancellationToken
    )
    {
        var url = FileUrl(locationCode, window, kind);
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token
            );
            var fetchedAt = DateTime.UtcNow;
            // A missing file is an answer (no session yet, or a holiday), not a fault to retry.
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new DelayedTradeFile(
                    SourceKey,
                    locationCode,
                    window,
                    DelayedTradeFetchOutcome.NoSession,
                    url.ToString(),
                    EuronextDelayedTradeTerms.TermsUrl,
                    null,
                    0,
                    fetchedAt,
                    null
                );
            if (
                (
                    response.StatusCode == HttpStatusCode.TooManyRequests
                    || (int)response.StatusCode >= 500
                )
                && attempt < MaxRetries
            )
            {
                await Task.Delay(RetryBackoff.Exponential(attempt), cancellationToken);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (
                response.RequestMessage?.RequestUri is { } actual
                && (
                    actual.Scheme != "https"
                    || actual.Host != "marketdata.euronext.com"
                    || !actual.IsDefaultPort
                )
            )
                throw new InvalidDataException("Euronext response left its official HTTPS origin.");
            if (response.Content.Headers.ContentLength > MaxZipBytes)
                throw new InvalidDataException("Euronext trades file exceeds the capture limit.");
            var content = await ReadBounded(response, timeout.Token);
            return new DelayedTradeFile(
                SourceKey,
                locationCode,
                window,
                DelayedTradeFetchOutcome.Served,
                url.ToString(),
                EuronextDelayedTradeTerms.TermsUrl,
                Convert.ToHexStringLower(SHA256.HashData(content)),
                content.Length,
                fetchedAt,
                content
            );
        }
    }

    public IEnumerable<DelayedTradePrint> Parse(
        DelayedTradeFile file,
        DelayedTradeParseCounters counters
    )
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Outcome != DelayedTradeFetchOutcome.Served || file.Content == null)
            return [];
        return EuronextTradesFileParser.Read(file.Content, counters);
    }

    private static async Task<byte[]> ReadBounded(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > MaxZipBytes)
                throw new InvalidDataException("Euronext trades file exceeds the capture limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
