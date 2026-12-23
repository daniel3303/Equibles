using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Xetra.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

// The recorded Deutsche Börse captures (TestAssets/Xetra/DelayedTrades/README.md) and a service that serves them the
// way the real one does: the listing, then each part as a redirect to a short-lived storage URL.
internal static class XetraFixture
{
    public const string Listing = "listing-2026-12-08T2233Z.json";
    public const string WholeMiddayPart = "DETR-posttrade-2026-12-07T11_00.json.gz";
    public const string EmptyPart = "DETR-posttrade-2026-12-08T00_00.json.gz";
    public static readonly DateOnly Session = new(2026, 12, 7);

    public static string Directory =>
        Path.Combine(AppContext.BaseDirectory, "TestAssets", "Xetra", "DelayedTrades");

    public static byte[] Bytes(string name) =>
        System.IO.File.ReadAllBytes(Path.Combine(Directory, name));

    public static byte[] Excerpt(string name) => Bytes(Path.Combine("excerpt", name));

    public static IReadOnlyList<string> ExcerptNames() =>
        System
            .IO.Directory.GetFiles(Path.Combine(Directory, "excerpt"), "*.json.gz")
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToList();

    public static string PartName(DateOnly day, int hour, int minute) =>
        $"DETR-posttrade-{day:yyyy-MM-dd}T{hour:00}_{minute:00}.json.gz";

    // The recorded listing with only the names that pass the filter: a session the fixture holds whole.
    public static byte[] ListingOf(Func<string, bool> keep)
    {
        var root = JsonNode.Parse(Bytes(Listing))!.AsObject();
        var files = root["CurrentFiles"]!
            .AsArray()
            .Select(node => node!.GetValue<string>())
            .Where(keep);
        root["CurrentFiles"] = new JsonArray(files.Select(name => (JsonNode)name).ToArray());
        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    public static byte[] ExcerptListing() => ListingOf(ExcerptNames().ToHashSet().Contains);

    public static byte[] Gzip(string ndjson)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(ndjson));
        return stream.ToArray();
    }

    // One row in the service's own field names; the defaults are an unflagged order-book print of SAP.
    public static string Row(
        string tradeId,
        DateTime tradedAt,
        decimal? price = 200m,
        decimal? quantity = 10m,
        string isin = "DE0007164600",
        string segment = "XETA",
        string tradingSystem = "CLOB",
        string flags = null,
        string currency = "EUR",
        DateTime? publishedAt = null
    )
    {
        var row = new JsonObject
        {
            ["messageId"] = "SYNTH",
            ["rts"] = 1,
            ["tradingDateAndTime"] = tradedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'00Z'"),
            ["instrumentIdentificationCode"] = isin,
            ["price"] = price,
            ["priceCurrency"] = currency,
            ["priceNotation"] = "MONE",
            ["quantity"] = quantity,
            ["venueOfExecution"] = segment,
            ["publicationDateAndTime"] = (publishedAt ?? tradedAt.AddMilliseconds(5)).ToString(
                "yyyy-MM-dd'T'HH:mm:ss.fffffff'00Z'"
            ),
            ["venueOfPublication"] = "XCEF",
            ["transactionIdentificationCode"] = tradeId,
            ["tradingSystem"] = tradingSystem,
        };
        if (flags != null)
            row["flags"] = flags;
        return row.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }
}

// Serves a listing and parts by name like the real service: the download answers 301 to a signed storage URL.
internal sealed class XetraServiceHandler(byte[] listing, Func<string, byte[]> part)
    : HttpMessageHandler
{
    public const string Bucket =
        "https://storage.googleapis.com/mv-cef-prod-europe-west3-private-min-by-min-files/DETR/";

    public List<Uri> Requests { get; } = [];
    public Queue<HttpStatusCode> ListingFailures { get; } = new();
    public Dictionary<string, Queue<HttpStatusCode>> StorageFailures { get; } = [];
    public HashSet<string> Missing { get; } = [];
    public Func<string, Uri> RedirectOf { get; set; } =
        name => new Uri($"{Bucket}{name}?X-Goog-Expires=2");

    public int ServiceRequests =>
        Requests.Count(uri => uri.Host == new Uri(XetraDelayedTradeSource.Origin).Host);

    public int DownloadsOf(string name) =>
        Requests.Count(uri =>
            uri.Host == XetraDelayedTradeSource.StorageHost && uri.AbsolutePath.EndsWith(name)
        );

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        var uri = request.RequestUri!;
        Requests.Add(uri);
        HttpResponseMessage Answer(HttpStatusCode status, byte[] body = null) =>
            new(status) { Content = new ByteArrayContent(body ?? []), RequestMessage = request };

        if (uri.Host == XetraDelayedTradeSource.StorageHost)
        {
            var stored = uri.Segments[^1];
            if (StorageFailures.TryGetValue(stored, out var failures) && failures.Count > 0)
                return Task.FromResult(Answer(failures.Dequeue()));
            return Task.FromResult(Answer(HttpStatusCode.OK, part(stored)));
        }
        if (uri.AbsolutePath == "/api/DETR-posttrade")
        {
            if (ListingFailures.Count > 0)
                return Task.FromResult(Answer(ListingFailures.Dequeue()));
            return Task.FromResult(Answer(HttpStatusCode.OK, listing));
        }
        const string download = "/api/download/";
        if (uri.AbsolutePath.StartsWith(download, StringComparison.Ordinal))
        {
            var name = uri.AbsolutePath[download.Length..];
            if (Missing.Contains(name))
                return Task.FromResult(Answer(HttpStatusCode.NotFound));
            var redirect = Answer(HttpStatusCode.MovedPermanently);
            redirect.Headers.Location = RedirectOf(name);
            return Task.FromResult(redirect);
        }
        throw new InvalidOperationException($"Unexpected request {uri}.");
    }
}

// Spends no wait and records each pause the client asked for.
internal sealed class RecordingRateLimiter : IRateLimiter
{
    public List<TimeSpan> Pauses { get; } = [];
    public int Waits { get; private set; }

    public Task WaitAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Waits++;
        return Task.CompletedTask;
    }

    public void PauseFor(TimeSpan duration) => Pauses.Add(duration);

    public bool IsThrottled => false;
}

internal sealed class FixedClock(DateTime utcNow) : TimeProvider
{
    public DateTime UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => new(UtcNow, TimeSpan.Zero);
}
