using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.Integrations.Xetra.DelayedTrades;

// Streams Deutsche Börse's delayed post-trade files: gzip, one JSON object per line holding the MiFIR post-trade
// fields. A spooled session is the minute parts' gzip members back to back, read as one stream, so a session is
// never held in memory. Each row is stated in the lane's MMT terms here, and only here:
//
// - venueOfExecution names a Xetra segment; every segment's trade binds to the listing stored under the operating
//   code XETR, and a segment outside Xetra keeps its own code and so matches no Xetra listing.
// - The mechanism comes from the segment and tradingSystem: CLOB on an order-book segment is the order book
//   (auctions included) and the only price-forming one; a midpoint segment is the dark book; an off-book segment is
//   off book; RETL is the retail service, which fills retail orders against liquidity providers' quotes; RFQT is a
//   request for quote. Anything else is "any other" and never forms a price.
// - flags: CANC and AMND are modifications; RFPT and BENC are benchmark flags; NLIQ, OILQ and PRIC are negotiated
//   trades; ALGO says nothing about the price; any other flag is kept as non-contributing, so a flag this parser
//   does not know never forms a price.
public static class XetraPostTradeParser
{
    public const string OperatingCode = "XETR";
    public const long MaxInflatedPartBytes = 256L * 1024 * 1024;
    public const long MaxInflatedSessionBytes = 4L * 1024 * 1024 * 1024;
    public const int MaxMalformedRows = 100;

    private const string OrderBook = "1";
    private const string QuoteDriven = "2";
    private const string DarkOrderBook = "3";
    private const string OffBook = "4";
    private const string RequestForQuote = "6";
    private const string OtherMechanism = "7";

    private static readonly IReadOnlySet<string> OrderBookSegments = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "XETA",
        "XETB",
        "XETS",
    };

    private static readonly IReadOnlySet<string> MidpointSegments = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "XEMA",
        "XEMB",
        "XEMI",
    };

    private static readonly IReadOnlySet<string> OffBookSegments = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "XETU",
        "XETV",
        "XETW",
    };

    private static readonly IReadOnlySet<string> BenchmarkFlags = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "RFPT",
        "BENC",
    };

    private static readonly IReadOnlySet<string> NegotiationFlags = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "NLIQ",
        "OILQ",
        "PRIC",
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static IEnumerable<DelayedTradePrint> Read(
        Stream gzip,
        long maxInflatedBytes,
        DelayedTradeParseCounters counters
    )
    {
        ArgumentNullException.ThrowIfNull(gzip);
        ArgumentNullException.ThrowIfNull(counters);
        // GZipStream reads every member of a multi-member stream, which is what a spooled session is.
        using var inflated = new GZipStream(gzip, CompressionMode.Decompress);
        using var reader = new StreamReader(
            new BoundedReadStream(inflated, maxInflatedBytes),
            System.Text.Encoding.UTF8
        );
        var lineNumber = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            counters.Rows++;
            var print = ReadRow(line, lineNumber);
            if (print == null)
            {
                counters.MalformedRows++;
                // A changed shape breaks most rows; a few stray ones scattered over a session's many parts do not,
                // so a part read alone and the whole session spooled agree on what is a changed shape.
                if (
                    counters.MalformedRows > MaxMalformedRows
                    && counters.MalformedRows * 10L > counters.Rows
                )
                    throw new InvalidDataException(
                        $"More than {MaxMalformedRows} malformed rows, over a tenth of the rows read; the post-trade file changed shape."
                    );
                continue;
            }
            yield return print;
        }
    }

    public static DelayedTradePrint ReadRow(string line, int lineNumber)
    {
        Row row;
        try
        {
            row = JsonSerializer.Deserialize<Row>(line, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        if (
            row == null
            || row.Isin is not { Length: 12 }
            || row.Venue is not { Length: 4 }
            || string.IsNullOrWhiteSpace(row.TradeId)
            || row.Quantity == null
            || !TryReadUtc(row.TradedAt, out var tradedAt)
            || !TryReadUtc(row.PublishedAt, out var publishedAt)
        )
            return null;
        var flags = Flags(row.Flags);
        var modification =
            flags.Contains("CANC") ? DelayedTradeModification.Cancellation
            : flags.Contains("AMND") ? DelayedTradeModification.Amendment
            : DelayedTradeModification.None;
        return new DelayedTradePrint(
            row.Isin,
            Venue(row.Venue),
            tradedAt,
            publishedAt,
            row.Price ?? 0m,
            row.Quantity.Value,
            row.Currency?.Trim() ?? "",
            row.PriceNotation?.Trim() ?? "",
            modification,
            row.TradeId.Trim(),
            Mechanism(row.Venue, row.TradingSystem),
            Join(flags.Where(BenchmarkFlags.Contains)),
            Join(flags.Where(IsNonContributing)),
            Join(flags.Where(NegotiationFlags.Contains)),
            row.Price == null,
            lineNumber
        );
    }

    // A Xetra segment's trade belongs to the listing stored under the operating code.
    public static string Venue(string segment) =>
        OrderBookSegments.Contains(segment)
        || MidpointSegments.Contains(segment)
        || OffBookSegments.Contains(segment)
            ? OperatingCode
            : segment;

    public static string Mechanism(string segment, string tradingSystem)
    {
        if (MidpointSegments.Contains(segment))
            return DarkOrderBook;
        if (OffBookSegments.Contains(segment))
            return OffBook;
        return tradingSystem switch
        {
            "CLOB" when OrderBookSegments.Contains(segment) => OrderBook,
            "RETL" => QuoteDriven,
            "RFQT" => RequestForQuote,
            _ => OtherMechanism,
        };
    }

    private static bool IsNonContributing(string flag) =>
        flag != "ALGO"
        && flag != "CANC"
        && flag != "AMND"
        && !BenchmarkFlags.Contains(flag)
        && !NegotiationFlags.Contains(flag);

    private static List<string> Flags(string token) =>
        string.IsNullOrWhiteSpace(token)
            ? []
            : token
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

    private static string Join(IEnumerable<string> flags) => string.Join(',', flags);

    // The file states nanoseconds; a DateTime holds 100-nanosecond ticks, so the last two digits are dropped.
    internal static bool TryReadUtc(string token, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrEmpty(token) || !token.EndsWith('Z'))
            return false;
        var dot = token.IndexOf('.', StringComparison.Ordinal);
        var normalized = dot < 0 || token.Length - dot - 2 <= 7 ? token : token[..(dot + 8)] + "Z";
        if (
            !DateTimeOffset.TryParse(
                normalized,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var parsed
            )
            || parsed.Offset != TimeSpan.Zero
        )
            return false;
        utc = parsed.UtcDateTime;
        return true;
    }

    private sealed class Row
    {
        [JsonPropertyName("instrumentIdentificationCode")]
        public string Isin { get; set; }

        [JsonPropertyName("venueOfExecution")]
        public string Venue { get; set; }

        [JsonPropertyName("tradingDateAndTime")]
        public string TradedAt { get; set; }

        [JsonPropertyName("publicationDateAndTime")]
        public string PublishedAt { get; set; }

        [JsonPropertyName("price")]
        public decimal? Price { get; set; }

        [JsonPropertyName("quantity")]
        public decimal? Quantity { get; set; }

        [JsonPropertyName("priceCurrency")]
        public string Currency { get; set; }

        [JsonPropertyName("priceNotation")]
        public string PriceNotation { get; set; }

        [JsonPropertyName("transactionIdentificationCode")]
        public string TradeId { get; set; }

        [JsonPropertyName("tradingSystem")]
        public string TradingSystem { get; set; }

        [JsonPropertyName("flags")]
        public string Flags { get; set; }
    }

    // Counts inflated bytes as they pass so a gzip bomb stops at the cap instead of filling memory.
    private sealed class BoundedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            _read += read;
            if (_read > limit)
                throw new InvalidDataException(
                    "The post-trade file exceeds the inflated size cap."
                );
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
