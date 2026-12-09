using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.Integrations.Xetra.DelayedTrades;

// Deutsche Börse's delayed post-trade file service (MiFIR article 13): one gzip part per minute of publication,
// each served about 15 minutes after its minute and kept until midnight of the next business day. The listing
// names every part the service holds; a part's download answers with a redirect to a storage URL signed for a
// couple of seconds, which is followed at once and asked again from the service when it has expired.
public partial class XetraDelayedTradeSource : IIncrementalDelayedTradeSource
{
    public const string Origin = "https://mfs.deutsche-boerse.com";
    public const string StorageHost = "storage.googleapis.com";
    public const int MaxListingBytes = 8 * 1024 * 1024;
    public const int MaxPartBytes = 64 * 1024 * 1024;

    // The service refuses more than about 30 requests a minute from one address and answers 429 until the minute
    // turns; 20 a minute keeps a third of that free. Storage downloads are another host and are not counted.
    public const int RequestsPerMinute = 20;
    private const int MaxAttempts = 4;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);
    private static readonly IRateLimiter SharedLimiter = new RateLimiter(
        RequestsPerMinute,
        TimeSpan.FromMinutes(1)
    );

    private readonly HttpClient _httpClient;
    private readonly IRateLimiter _limiter;
    private readonly TimeProvider _clock;

    public XetraDelayedTradeSource(HttpClient httpClient)
        : this(httpClient, SharedLimiter, TimeProvider.System) { }

    internal XetraDelayedTradeSource(
        HttpClient httpClient,
        IRateLimiter limiter,
        TimeProvider clock
    )
    {
        _httpClient = httpClient;
        _limiter = limiter;
        _clock = clock;
    }

    public string SourceKey => XetraDelayedTradeTerms.SourceKey;
    public DelayedTradeAttribution Attribution => XetraDelayedTradeTerms.Attribution;

    public static Uri ListingUrl(string locationCode) =>
        new($"{Origin}/api/{Prefix(locationCode)}");

    public static Uri PartUrl(string partName) => new($"{Origin}/api/download/{partName}");

    public async Task<IReadOnlyList<DelayedTradePart>> ListParts(
        string locationCode,
        CancellationToken cancellationToken
    )
    {
        var url = ListingUrl(locationCode);
        var (status, body, _) = await Send(url, MaxListingBytes, cancellationToken);
        if (status != HttpStatusCode.OK)
            throw new HttpRequestException(
                $"The post-trade listing answered {(int)status}.",
                null,
                status
            );
        return ReadListing(body, locationCode);
    }

    // The listing is a JSON object naming its prefix and every file it serves; the daily summary files it also
    // names are not parts, a name in any other shape is ignored rather than guessed at, and a name listed twice is
    // one part, so a session never spools a part twice.
    public static IReadOnlyList<DelayedTradePart> ReadListing(byte[] json, string locationCode)
    {
        var prefix = Prefix(locationCode);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (
            !root.TryGetProperty("SourcePrefix", out var source)
            || source.GetString() != prefix
            || !root.TryGetProperty("CurrentFiles", out var files)
            || files.ValueKind != JsonValueKind.Array
        )
            throw new InvalidDataException("The post-trade listing changed shape.");
        var parts = new List<DelayedTradePart>();
        foreach (var file in files.EnumerateArray())
        {
            var name = file.GetString();
            var match = name == null ? null : PartName().Match(name);
            if (match is not { Success: true } || match.Groups["prefix"].Value != prefix)
                continue;
            var minute = DateTime.ParseExact(
                match.Groups["minute"].Value,
                "yyyy-MM-dd'T'HH'_'mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
            );
            parts.Add(
                new DelayedTradePart(
                    name,
                    DateOnly.FromDateTime(minute),
                    minute,
                    PartUrl(name).ToString()
                )
            );
        }
        return parts
            .DistinctBy(part => part.Name, StringComparer.Ordinal)
            .OrderBy(part => part.MinuteUtc)
            .ThenBy(part => part.Name)
            .ToList();
    }

    public async Task<DelayedTradeFile> FetchPart(
        string locationCode,
        DelayedTradePart part,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(part);
        var url = PartUrl(part.Name);
        for (var attempt = 1; ; attempt++)
        {
            var (status, body, location) = await Send(url, MaxPartBytes, cancellationToken);
            var fetchedAt = _clock.GetUtcNow().UtcDateTime;
            // An expired part is an answer, not a fault to retry: the service no longer holds it.
            if (status == HttpStatusCode.NotFound)
                return File(locationCode, DelayedTradeWindow.CurrentSession, part, fetchedAt, null);
            if (status == HttpStatusCode.OK)
                return File(locationCode, DelayedTradeWindow.CurrentSession, part, fetchedAt, body);
            if (IsRedirect(status))
            {
                var target = StorageTarget(location, part.Name);
                var (storageStatus, content) = await Download(target, cancellationToken);
                if (storageStatus == HttpStatusCode.OK)
                    return File(
                        locationCode,
                        DelayedTradeWindow.CurrentSession,
                        part,
                        _clock.GetUtcNow().UtcDateTime,
                        content
                    );
                // The signature outlives the redirect by seconds; a refusal means it expired, so ask again.
                if (attempt < MaxAttempts)
                    continue;
                throw new HttpRequestException(
                    $"The storage download of {part.Name} answered {(int)storageStatus}.",
                    null,
                    storageStatus
                );
            }
            throw new HttpRequestException(
                $"The post-trade part {part.Name} answered {(int)status}.",
                null,
                status
            );
        }
    }

    public async Task<DelayedTradeFile> FetchSession(
        string locationCode,
        DelayedTradeWindow window,
        IReadOnlyList<DelayedTradePart> parts,
        string spoolPath,
        IDelayedTradePartStore store,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentException.ThrowIfNullOrEmpty(spoolPath);
        if (parts.Count == 0)
            throw new ArgumentException("A session has at least one part.", nameof(parts));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        await using (
            var spool = new FileStream(
                spoolPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                useAsync: true
            )
        )
        {
            foreach (var part in parts.OrderBy(part => part.MinuteUtc).ThenBy(part => part.Name))
            {
                var content = store?.Held(part);
                if (content == null)
                {
                    var file = await FetchPart(locationCode, part, cancellationToken);
                    if (file.Outcome != DelayedTradeFetchOutcome.Served)
                        throw new InvalidDataException(
                            $"The post-trade part {part.Name} expired while its session was read."
                        );
                    content = file.Content;
                    store?.Keep(part, content);
                }
                hash.AppendData(content);
                await spool.WriteAsync(content, cancellationToken);
                bytes += content.Length;
            }
        }
        return new DelayedTradeFile(
            SourceKey,
            locationCode,
            window,
            DelayedTradeFetchOutcome.Served,
            ListingUrl(locationCode).ToString(),
            XetraDelayedTradeTerms.TermsUrl,
            Convert.ToHexStringLower(hash.GetHashAndReset()),
            bytes,
            _clock.GetUtcNow().UtcDateTime,
            null
        )
        {
            SpoolPath = spoolPath,
        };
    }

    // A session is many parts here, so the lane reads it through ListParts, FetchPart and FetchSession; the
    // whole-file read of the base seam would have to guess which listed day is the previous session.
    public Task<DelayedTradeFile> Fetch(
        string locationCode,
        DelayedTradeWindow window,
        CancellationToken cancellationToken
    ) =>
        throw new NotSupportedException(
            "Deutsche Börse publishes each session as many parts; read them through ListParts, FetchPart and FetchSession."
        );

    public IEnumerable<DelayedTradePrint> Parse(
        DelayedTradeFile file,
        DelayedTradeParseCounters counters
    )
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Outcome != DelayedTradeFetchOutcome.Served)
            return [];
        if (file.SpoolPath != null)
            return ReadSpool(file.SpoolPath, counters);
        if (file.Content == null)
            return [];
        return XetraPostTradeParser.Read(
            new MemoryStream(file.Content, writable: false),
            XetraPostTradeParser.MaxInflatedPartBytes,
            counters
        );
    }

    private static IEnumerable<DelayedTradePrint> ReadSpool(
        string path,
        DelayedTradeParseCounters counters
    )
    {
        // Opened only when enumerated, so every enumeration re-reads the spool from the start.
        foreach (
            var print in XetraPostTradeParser.Read(
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920),
                XetraPostTradeParser.MaxInflatedSessionBytes,
                counters
            )
        )
            yield return print;
    }

    // Every part is a gzip member, even an empty one; anything else would break a spooled session's stream.
    private DelayedTradeFile File(
        string locationCode,
        DelayedTradeWindow window,
        DelayedTradePart part,
        DateTime fetchedAt,
        byte[] content
    ) =>
        content is { Length: > 0 }
        && (content.Length < 2 || content[0] != 0x1f || content[1] != 0x8b)
            ? throw new InvalidDataException($"The post-trade part {part.Name} is not gzip.")
            : new(
                SourceKey,
                locationCode,
                window,
                content == null
                    ? DelayedTradeFetchOutcome.NoSession
                    : DelayedTradeFetchOutcome.Served,
                part.SourceUrl,
                XetraDelayedTradeTerms.TermsUrl,
                content == null ? null : Convert.ToHexStringLower(SHA256.HashData(content)),
                content?.Length ?? 0,
                fetchedAt,
                content
            );

    // One paced request to the service; a 429 holds every caller of this process until the minute turns.
    private async Task<(HttpStatusCode Status, byte[] Body, Uri Location)> Send(
        Uri url,
        int maxBytes,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            await _limiter.WaitAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token
            );
            if (
                (
                    response.StatusCode == HttpStatusCode.TooManyRequests
                    || (int)response.StatusCode >= 500
                )
                && attempt < MaxAttempts
            )
            {
                var now = _clock.GetUtcNow();
                var nextMinute = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute)).AddMinutes(1);
                _limiter.PauseFor(nextMinute - now + TimeSpan.FromSeconds(2));
                continue;
            }
            CheckOrigin(response, url);
            if (IsRedirect(response.StatusCode))
                return (response.StatusCode, null, response.Headers.Location);
            if (response.StatusCode != HttpStatusCode.OK)
                return (response.StatusCode, null, null);
            return (
                response.StatusCode,
                await ReadBounded(response, maxBytes, timeout.Token),
                null
            );
        }
    }

    private async Task<(HttpStatusCode Status, byte[] Body)> Download(
        Uri target,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token
        );
        if (response.StatusCode != HttpStatusCode.OK)
            return (response.StatusCode, null);
        if (
            response.RequestMessage?.RequestUri is { } actual
            && (actual.Scheme != "https" || actual.Host != StorageHost || !actual.IsDefaultPort)
        )
            throw new InvalidDataException("The post-trade download left its storage origin.");
        return (response.StatusCode, await ReadBounded(response, MaxPartBytes, timeout.Token));
    }

    // The redirect must stay on HTTPS storage and name the very part asked for; nothing else is followed.
    internal static Uri StorageTarget(Uri location, string partName)
    {
        if (
            location is not { IsAbsoluteUri: true }
            || location.Scheme != "https"
            || location.Host != StorageHost
            || !location.IsDefaultPort
            || !location.AbsolutePath.EndsWith("/" + partName, StringComparison.Ordinal)
        )
            throw new InvalidDataException(
                $"The post-trade download of {partName} redirected off its storage origin."
            );
        return location;
    }

    private static void CheckOrigin(HttpResponseMessage response, Uri asked)
    {
        if (
            response.RequestMessage?.RequestUri is { } actual
            && (
                actual.Scheme != asked.Scheme
                || actual.Host != asked.Host
                || actual.Port != asked.Port
            )
        )
            throw new InvalidDataException("The post-trade service left its official origin.");
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status
            is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect;

    private static string Prefix(string locationCode)
    {
        if (
            string.IsNullOrWhiteSpace(locationCode)
            || locationCode.Length > 8
            || !locationCode.All(char.IsAsciiLetterUpper)
        )
            throw new ArgumentException(
                "A Deutsche Börse location code is a short upper-case token."
            );
        return $"{locationCode}-posttrade";
    }

    private static async Task<byte[]> ReadBounded(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken cancellationToken
    )
    {
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("The post-trade file exceeds the capture limit.");
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > maxBytes)
                throw new InvalidDataException("The post-trade file exceeds the capture limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    [GeneratedRegex(
        @"^(?<prefix>[A-Z]{1,8}-posttrade)-(?<minute>\d{4}-\d{2}-\d{2}T\d{2}_\d{2})\.json\.gz$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex PartName();
}
