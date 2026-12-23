using System.Net;
using System.Net.Http.Headers;
using Equibles.Integrations.Common.Http;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Common.Retry;
using Equibles.Integrations.XbrlFilings.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.Integrations.XbrlFilings;

// Plain unauthenticated GETs against the filing index and the reports it addresses. The host is a nonprofit
// serving the whole European corpus for free, so every call waits a full second behind the one before it.
public partial class XbrlFilingsClient(
    HttpClient httpClient,
    ILogger<XbrlFilingsClient> logger = null
)
{
    private static readonly Uri Origin = new("https://filings.xbrl.org");
    private const string IndexAccept = "application/vnd.api+json";
    private const int MaxIndexBytes = 4_000_000;

    // The largest report sampled across twelve markets was 125 MB, and the extractor has handled a 201 MB
    // envelope in production, so the cap refuses an outlier rather than bounding the ordinary case.
    public const int MaxReportBytes = 160_000_000;

    // The host asks for no key and states no quota, which is exactly why the pace is stated here instead.
    internal const int MinimumRequestIntervalSeconds = 1;

    // The typed client is transient, so the pace is shared statically, as GLEIF's and BME's are. The interval
    // is a constant, so no ordering between static fields can leave this limiter pacing nothing.
    private static readonly IRateLimiter HostPace = new RateLimiter(
        1,
        TimeSpan.FromSeconds(MinimumRequestIntervalSeconds)
    );

    // Every request the client makes waits its turn here; a caller may hold it to a pace of its own.
    internal IRateLimiter Pace { get; init; } = HostPace;

    // A refusal closes the host to every caller in the process, not only the one refused: the host has kept
    // refusing for as long as several callers retried side by side, and each retry renewed its limit. The typed
    // client is transient, so the gate is shared statically, as the pace is.
    private static readonly ThrottleGate HostGate = new(
        TimeProvider.System,
        RefusalPause,
        TimeSpan.FromMinutes(MaxThrottlePauseMinutes)
    );

    internal ThrottleGate Gate { get; init; } = HostGate;

    // One issuer's filings, one report or one package read waits as long as its five doubling retries always
    // did, about a minute, and gives up at once, sending nothing, when the gate is closed for longer. The refusal
    // is the host's, never the item's, so a caller retries the item on a later cycle.
    internal const int MaxItemThrottleRetries = 5;

    internal static readonly TimeSpan ItemThrottlePatience = Enumerable
        .Range(0, MaxItemThrottleRetries)
        .Aggregate(TimeSpan.Zero, (sum, attempt) => sum + RetryBackoff.Exponential(attempt));

    // A request the host never answered in full is sent again after a doubling wait of its own, about eight minutes
    // in all for a page of the corpus: a restart of the host is waited out, a longer outage is not. An item's
    // retries also end with its patience, so neither a timeout nor a long download is repeated at once.
    internal const int MaxDropRetries = 8;

    // The host states no quota. A run of refusals closes it on the doubling pauses first; past those, its limit
    // has outlasted every short pause and lifted only after a quiet eight minutes, so the gate then stays closed
    // ten minutes, then twenty, then the ceiling. A Retry-After the host states can lengthen a closure, up to the
    // ceiling, never shorten it.
    internal const int LongThrottlePauseMinutes = 10;
    internal const int MaxThrottlePauseMinutes = 30;

    internal static TimeSpan RefusalPause(int refusals) =>
        refusals <= MaxItemThrottleRetries
            ? RetryBackoff.Exponential(refusals - 1)
            : TimeSpan.FromMinutes(
                Math.Min(
                    MaxThrottlePauseMinutes,
                    LongThrottlePauseMinutes
                        * Math.Pow(2, Math.Min(refusals - MaxItemThrottleRetries - 1, 8))
                )
            );

    private readonly ILogger _logger = logger ?? NullLogger<XbrlFilingsClient>.Instance;

    public static Uri IndexUrl(string countryCode, int pageNumber, int pageSize) =>
        new(
            Origin,
            $"/api/filings?include=entity&filter%5Bcountry%5D={Uri.EscapeDataString(countryCode)}"
                + $"&page%5Bsize%5D={pageSize}&page%5Bnumber%5D={pageNumber}"
        );

    // The whole corpus, unfiltered. A filing's country is where the report was FILED, which need not be the
    // country of the market the issuer is listed on, so filtering by market country would miss an issuer that
    // files elsewhere. The index states its own total, so the caller knows where to stop.
    public static Uri IndexUrl(int pageNumber, int pageSize) =>
        new(
            Origin,
            $"/api/filings?include=entity&page%5Bsize%5D={pageSize}&page%5Bnumber%5D={pageNumber}"
        );

    // One issuer's filings, every period and language, found by the LEI the index records for the entity.
    public static Uri EntityIndexUrl(string legalEntityIdentifier, int pageNumber, int pageSize) =>
        new(
            Origin,
            "/api/filings?include=entity&filter%5Bentity.identifier%5D="
                + Uri.EscapeDataString(legalEntityIdentifier)
                + $"&page%5Bsize%5D={pageSize}&page%5Bnumber%5D={pageNumber}"
        );

    public async Task<XbrlFilingPage> GetFilingsOf(
        string legalEntityIdentifier,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(legalEntityIdentifier))
            throw new ArgumentException("An LEI is required.", nameof(legalEntityIdentifier));
        var json = await ReadText(
            EntityIndexUrl(legalEntityIdentifier, pageNumber, pageSize),
            MaxIndexBytes,
            IndexAccept,
            wholeCorpus: false,
            cancellationToken
        );
        return XbrlFilingsParser.Read(json, Origin);
    }

    public async Task<XbrlFilingPage> GetFilings(
        string countryCode,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            throw new ArgumentException("A country is required.", nameof(countryCode));
        var json = await ReadText(
            IndexUrl(countryCode, pageNumber, pageSize),
            MaxIndexBytes,
            IndexAccept,
            wholeCorpus: false,
            cancellationToken
        );
        return XbrlFilingsParser.Read(json, Origin);
    }

    // A page of the whole corpus waits out the host's refusals however long they last: giving up would restart a
    // read hundreds of pages long from its first page.
    public async Task<XbrlFilingPage> GetFilings(
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        var json = await ReadText(
            IndexUrl(pageNumber, pageSize),
            MaxIndexBytes,
            IndexAccept,
            wholeCorpus: true,
            cancellationToken
        );
        return XbrlFilingsParser.Read(json, Origin);
    }

    // The report is read at the address the index stated, up to the caller's own ceiling. A body past the
    // cap throws rather than truncating, because a half-read report parses into a plausible but short set
    // of facts. This host states no content length, so the ceiling is only reached after that many bytes of
    // the body have been read; a caller that refuses reports on it must remember the refusal, not repeat it.
    public async Task<SameOriginPayload> GetReport(
        Uri reportUrl,
        int maxBytes = MaxReportBytes,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(reportUrl);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        return await Send(
            onResponse =>
                SameOriginBinaryReader.Read(
                    httpClient,
                    Origin,
                    reportUrl,
                    Math.Min(maxBytes, MaxReportBytes),
                    cancellationToken,
                    onResponse: onResponse
                ),
            wholeCorpus: false,
            cancellationToken
        );
    }

    // A package's taxonomy files stay small (Legrand's run to a few kilobytes each) while its report runs to 100 MB, so
    // the caps refuse an outlier package rather than bounding an ordinary one.
    public const int MaxPackageTaxonomyFiles = 64;
    public const int MaxPackageTaxonomyBytes = 32_000_000;

    // Room for a local header's name and extra field, which may differ from the directory's copy.
    private const int LocalHeaderAllowance = 4_096;

    // A run of adjacent taxonomy files is one request while the bytes between two files stay within the gap and the
    // run within the length.
    private const int MaxRunGap = 1_000_000;
    private const int MaxRunLength = 8_000_000;

    // A report package's own taxonomy files (schemas, linkbases and its catalog), keyed by their path in the package
    // and read by byte range: one read for the end of the file and its directory, then one per run of adjacent files,
    // so the report the package also holds is never downloaded. A host that answers without a byte range is refused.
    public async Task<IReadOnlyDictionary<string, byte[]>> GetPackageTaxonomy(
        Uri packageUrl,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(packageUrl);
        var (tail, total) = await ReadRange(
            packageUrl,
            null,
            ReportPackageDirectory.TailLength,
            cancellationToken
        );
        var (offset, length) = ReportPackageDirectory.Directory(tail);
        if (length > MaxPackageTaxonomyBytes)
            throw new SameOriginSizeException(
                "The report package directory exceeds the capture limit."
            );
        var tailStart = total - tail.Length;
        var directory =
            offset >= tailStart && offset + length <= total
                ? tail.AsSpan((int)(offset - tailStart), length).ToArray()
                : (await ReadRange(packageUrl, offset, length, cancellationToken)).Bytes;
        var entries = ReportPackageDirectory
            .Entries(directory)
            .Where(entry =>
                entry.Name.EndsWith(".xsd", StringComparison.OrdinalIgnoreCase)
                || entry.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        if (
            entries.Count > MaxPackageTaxonomyFiles
            || entries.Sum(entry => (long)entry.Uncompressed) > MaxPackageTaxonomyBytes
            || entries.Sum(entry => (long)entry.Compressed) > MaxPackageTaxonomyBytes
        )
            throw new SameOriginSizeException(
                "The report package taxonomy exceeds the capture limit."
            );
        foreach (var entry in entries)
        {
            // A directory is the package's own claim about itself; an entry it places past the end is refused.
            if (
                entry.LocalOffset + (long)ReportPackageDirectory.LocalHeaderLength > total
                || entry.LocalOffset + (long)entry.Compressed > total
            )
                throw new InvalidDataException(
                    "A report package entry lies past the end of the file."
                );
        }
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var run in Runs(entries, total))
        {
            var runStart = run[0].LocalOffset;
            var runEnd = run.Max(entry => EntryEnd(entry, total));
            var block = (
                await ReadRange(packageUrl, runStart, (int)(runEnd - runStart), cancellationToken)
            ).Bytes;
            foreach (var entry in run)
            {
                var local = (int)(entry.LocalOffset - runStart);
                var header = block[
                    local..Math.Min(block.Length, local + ReportPackageDirectory.LocalHeaderLength)
                ];
                var start = ReportPackageDirectory.DataStart(header);
                // A local extra field longer than the allowance pushes the data past the run's read.
                var data =
                    start < 0 || local + start + (long)entry.Compressed > block.Length
                        ? await ReadEntry(packageUrl, entry, total, cancellationToken)
                        : block.AsSpan(local + start, (int)entry.Compressed).ToArray();
                files[entry.Name] = ReportPackageDirectory.Inflate(entry, data);
            }
        }
        return files;
    }

    // Where an entry's read ends: its local header, the allowance for the header's name and extra field, and the data.
    private static long EntryEnd(ReportPackageEntry entry, long total) =>
        Math.Min(
            entry.LocalOffset
                + ReportPackageDirectory.LocalHeaderLength
                + LocalHeaderAllowance
                + (long)entry.Compressed,
            total
        );

    // Entries in file order, grouped while the next one begins within the gap of the last one's end and the run stays
    // within its size: one host request is worth more than the few bytes read between neighbours.
    private static List<List<ReportPackageEntry>> Runs(List<ReportPackageEntry> entries, long total)
    {
        var runs = new List<List<ReportPackageEntry>>();
        var end = 0L;
        foreach (var entry in entries.OrderBy(entry => entry.LocalOffset))
        {
            var entryEnd = EntryEnd(entry, total);
            if (
                runs.Count > 0
                && entry.LocalOffset - end <= MaxRunGap
                && Math.Max(end, entryEnd) - runs[^1][0].LocalOffset <= MaxRunLength
            )
            {
                runs[^1].Add(entry);
                end = Math.Max(end, entryEnd);
            }
            else
            {
                runs.Add([entry]);
                end = entryEnd;
            }
        }
        return runs;
    }

    // One entry read on its own, for one a run's read did not reach the end of.
    private async Task<byte[]> ReadEntry(
        Uri packageUrl,
        ReportPackageEntry entry,
        long total,
        CancellationToken cancellationToken
    )
    {
        var span = Math.Min(
            ReportPackageDirectory.LocalHeaderLength
                + LocalHeaderAllowance
                + (long)entry.Compressed,
            total - entry.LocalOffset
        );
        var read = (
            await ReadRange(packageUrl, entry.LocalOffset, (int)span, cancellationToken)
        ).Bytes;
        var start = ReportPackageDirectory.DataStart(read);
        if (start < 0 || start + (long)entry.Compressed > read.Length)
        {
            if (start < 0)
                throw new InvalidDataException("A report package entry was read short.");
            read = (
                await ReadRange(
                    packageUrl,
                    entry.LocalOffset,
                    checked(start + (int)entry.Compressed),
                    cancellationToken
                )
            ).Bytes;
            if (start + (long)entry.Compressed > read.Length)
                throw new InvalidDataException("A report package entry was read short.");
        }
        return read.AsSpan(start, (int)entry.Compressed).ToArray();
    }

    // A partial answer must state the file's length and the range asked for, clamped to the end of the file.
    private static bool IsRangeAsked(ContentRangeHeaderValue range, long? from, int length)
    {
        if (range is not { HasLength: true, HasRange: true })
            return false;
        var end = from is { } start
            ? Math.Min(start + length, range.Length.Value) - 1
            : range.Length.Value - 1;
        return range.To == end && (from == null || range.From == from);
    }

    // One byte range of a file on the origin: the last `length` bytes when `from` is null. The answer must be a
    // partial response that states the file's length, and it is never read past what was asked for.
    private async Task<(byte[] Bytes, long Total)> ReadRange(
        Uri uri,
        long? from,
        int length,
        CancellationToken cancellationToken
    )
    {
        if (!SameOriginBinaryReader.IsOnOrigin(Origin, uri))
            throw new InvalidDataException($"{uri} is not on {Origin.Host}.");
        return await Send(
            async onResponse =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Range = from is { } start
                    ? new RangeHeaderValue(start, start + length - 1)
                    : new RangeHeaderValue(null, length);
                using var response = await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken
                );
                onResponse(response);
                response.EnsureSuccessStatusCode();
                if (
                    response.RequestMessage?.RequestUri is { } actual
                    && !SameOriginBinaryReader.IsOnOrigin(Origin, actual)
                )
                    throw new InvalidDataException(
                        $"{Origin.Host} response left its official origin."
                    );
                var range = response.Content.Headers.ContentRange;
                if (
                    response.StatusCode != HttpStatusCode.PartialContent
                    || !IsRangeAsked(range, from, length)
                )
                    throw new InvalidDataException(
                        $"{Origin.Host} answered a package read without the byte range asked for."
                    );
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var output = new MemoryStream();
                var buffer = new byte[16_384];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    if (output.Length + read > length)
                        throw new SameOriginSizeException(
                            $"{Origin.Host} sent more than the byte range asked for."
                        );
                    output.Write(buffer, 0, read);
                }
                // A short body would silently drop the directory's last entries or an entry's tail.
                if (output.Length != range.To - range.From + 1)
                    throw new InvalidDataException(
                        $"{Origin.Host} sent less than the byte range it stated."
                    );
                return (output.ToArray(), range.Length.Value);
            },
            wholeCorpus: false,
            cancellationToken
        );
    }

    private async Task<string> ReadText(
        Uri uri,
        int maxBytes,
        string accept,
        bool wholeCorpus,
        CancellationToken cancellationToken
    )
    {
        return await Send(
            onResponse =>
                SameOriginTextReader.Read(
                    httpClient,
                    Origin,
                    uri,
                    maxBytes,
                    cancellationToken,
                    accept,
                    onResponse
                ),
            wholeCorpus,
            cancellationToken
        );
    }

    // Every request passes the host's gate and then its pace. A refused one is sent again only through the gate,
    // so it waits out the closure its own refusal opened; the read reports the answer as soon as it arrives. One
    // whose connection dropped says nothing about the host, so it waits by itself and then takes its turn again.
    private async Task<T> Send<T>(
        Func<Action<HttpResponseMessage>, Task<T>> read,
        bool wholeCorpus,
        CancellationToken cancellationToken
    )
    {
        var deadline = Gate.Deadline(wholeCorpus ? Timeout.InfiniteTimeSpan : ItemThrottlePatience);
        var refusals = 0;
        var drops = 0;
        while (true)
        {
            TimeSpan pause;
            using (
                var pass =
                    await Gate.Enter(deadline, Pace.WaitAsync, cancellationToken)
                    ?? throw new HttpRequestException(
                        $"{Origin.Host} is refusing requests; this one was not sent.",
                        null,
                        HttpStatusCode.TooManyRequests
                    )
            )
            {
                try
                {
                    return await read(response => Answer(pass, response));
                }
                catch (HttpRequestException ex)
                    when (ex.StatusCode == HttpStatusCode.TooManyRequests
                        && (wholeCorpus || refusals < MaxItemThrottleRetries)
                    )
                {
                    // The refusal has closed the gate, so the next turn waits out its closure.
                    refusals++;
                    continue;
                }
                catch (Exception ex)
                    when (IsDropped(ex, cancellationToken)
                        && drops < MaxDropRetries
                        && Gate.Deadline(RetryBackoff.Exponential(drops)) <= deadline
                    )
                {
                    pause = RetryBackoff.Exponential(drops);
                    drops++;
                    LogDropped(_logger, ex, Origin.Host, pause, drops);
                }
            }
            // Waited only once the pass is released: a probe kept through it would hold every other caller too.
            await Task.Delay(pause, Gate.Time, cancellationToken);
        }
    }

    // The host gave no whole answer: the connection failed, the body was cut off, or the client's own timeout ran
    // out. A status is an answer, and so is a body past the ceiling, which is an IOException as a cut one is.
    private static bool IsDropped(Exception exception, CancellationToken cancellationToken) =>
        exception switch
        {
            HttpRequestException request => request.StatusCode == null,
            SameOriginSizeException => false,
            IOException => true,
            OperationCanceledException => !cancellationToken.IsCancellationRequested,
            _ => false,
        };

    private void Answer(ThrottlePass pass, HttpResponseMessage response)
    {
        if (pass.Answer(response) is { } closure)
            LogGateClosed(
                _logger,
                Origin.Host,
                closure.RetryAfter?.ToString() ?? "none",
                closure.Pause,
                closure.Refusals
            );
    }

    // A warning, so a log that keeps only warnings still shows whether the host states a Retry-After, and the
    // pause beside it shows when the schedule outlasted the stated wait.
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "{Host} refused a request (429, Retry-After {RetryAfter}); nothing is sent to it for {Pause}, refusal {Refusals} in a row"
    )]
    private static partial void LogGateClosed(
        ILogger logger,
        string host,
        string retryAfter,
        TimeSpan pause,
        int refusals
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "{Host} did not answer a request in full; it is sent again in {Pause}, retry {Retry}"
    )]
    private static partial void LogDropped(
        ILogger logger,
        Exception exception,
        string host,
        TimeSpan pause,
        int retry
    );
}
