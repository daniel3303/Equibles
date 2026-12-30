using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CommonStocks.Repositories.Models;

namespace Equibles.Mcp.Contracts;

/// <summary>
/// Optional reader of a bare US ticker no company trades anymore: a delisted company's ticker, a former ticker of
/// a company that trades under another one now, or another security of a company. A tool consults it only after
/// its own current-ticker lookup misses, so a ticker that trades, a <c>MIC:TICKER</c> symbol and every answer that
/// resolves today read exactly as before, with no extra work on a hit.
///
/// Nothing is registered by default and none is required: without a source, every tool answers a retired ticker
/// with its own miss. The host owns the rule (which stored listing, security and registration data make a ticker
/// retired, and two former claimants fail closed) and the wording of the note an answer leads with.
/// </summary>
public interface IRetiredTickerSource
{
    /// <summary>
    /// The retired ticker's answer for one kind of read, or <c>null</c> when the ticker is not one retired US
    /// ticker (the tool's own miss stands). A match with a <see cref="RetiredTickerMatch.Refusal"/> is the answer.
    /// </summary>
    Task<RetiredTickerMatch> Resolve(string ticker, RetiredTickerRead read);

    /// <summary>
    /// Why a read only a trading listing can answer (<paramref name="what"/>, such as "fund holders") has no answer
    /// for a retired ticker, naming only the stored reads that do answer it; <c>null</c> when the ticker is not one.
    /// </summary>
    Task<string> DescribeLiveOnlyMiss(string ticker, string what);
}

/// <summary>What a read takes from a retired ticker.</summary>
public enum RetiredTickerRead
{
    /// <summary>History kept per symbol (short data, fails-to-deliver, congressional trades): the retired line's own.</summary>
    Listing,

    /// <summary>The company's data (holdings, ownership, holder signals): the company the ticker stood for.</summary>
    Company,

    /// <summary>
    /// A company's filing list, scoped by its ticker string: the host returns a
    /// <see cref="RetiredTickerMatch.ReadTicker"/> that selects only that company's documents, or refuses.
    /// </summary>
    FilingList,

    /// <summary>A company's filing search, scoped by its ticker string under the same rule as the list.</summary>
    FilingSearch,

    /// <summary>
    /// Stored daily bars and dividends. A ticker change keeps one series on the line the company trades today, so the
    /// host names that line for a former ticker it proves was the same security, and the retired line's own otherwise.
    /// </summary>
    PriceHistory,

    /// <summary>
    /// A current close, which only a trading line has: the line the company trades today for a former ticker proven to be
    /// the same security, else <c>null</c>, and the tool's own miss stands.
    /// </summary>
    LatestPrice,
}

/// <summary>
/// A retired ticker's answer, or that of a line named by its ID. <see cref="Listing"/> is the US line the read takes: the retired one, or for a price read the
/// line the company trades today. <see cref="ReadTicker"/> is the ticker the read takes (that line's own for a
/// <see cref="RetiredTickerRead.Listing"/> or price read, the company's for the others);
/// <see cref="Note"/> is the line the answer leads with. A non-null <see cref="Refusal"/> is the whole answer.
/// </summary>
public sealed record RetiredTickerMatch(
    EquityIssuer Stock,
    EquityListing Listing,
    string ReadTicker,
    string Note,
    string Refusal = null
)
{
    /// <summary>
    /// The days that are the line's own, set when the request named it by its <see cref="UsListingId"/> and null for a
    /// ticker. Every read of the line's rows keeps to them.
    /// </summary>
    public UsListingDays Days { get; init; }

    public static RetiredTickerMatch Refused(string refusal) =>
        new(null, null, null, null, refusal);
}

public static class RetiredTickerSourceExtensions
{
    /// <summary>
    /// <see cref="AfterMiss(IRetiredTickerSource, string, RetiredTickerRead)"/>, plus the line a <see cref="UsListingId"/>
    /// names, which needs no source: exactly that line, trading or ended, never the one its company trades today. It has
    /// no latest price here: a read of a current state asks <see cref="LineOf"/> for a line that trades first.
    /// </summary>
    public static async Task<RetiredTickerMatch> AfterMiss(
        this IRetiredTickerSource source,
        EquityIssuerRepository issuers,
        string ticker,
        RetiredTickerRead read
    )
    {
        if (!UsListingId.TryParse(ticker, out var listingId))
            return await source.AfterMiss(ticker, read);
        if (read == RetiredTickerRead.LatestPrice)
            return null;
        var (stock, line) = await issuers.ResolveUsListingById(listingId);
        if (line == null)
            return RetiredTickerMatch.Refused(UsListingId.NotFound(listingId));
        if (read != RetiredTickerRead.Company)
            return new RetiredTickerMatch(stock, line, line.Ticker, null)
            {
                Days = await source.DaysOf(issuers, line),
            };
        var (company, readTicker, error) = await issuers.ResolveByTickerForHistory(ticker);
        return company == null
            ? RetiredTickerMatch.Refused(error)
            : new RetiredTickerMatch(company, line, readTicker, null);
    }

    /// <summary>
    /// <see cref="LiveOnlyMiss(IRetiredTickerSource, string, string)"/>, plus the refusal of a listing ID: an ended line
    /// says what became of it. A line that trades is asked for by its ticker before this.
    /// </summary>
    public static async Task<string> LiveOnlyMiss(
        this IRetiredTickerSource source,
        EquityIssuerRepository issuers,
        string ticker,
        string what
    )
    {
        if (!UsListingId.TryParse(ticker, out var listingId))
            return await source.LiveOnlyMiss(ticker, what);
        var (stock, line) = await issuers.ResolveUsListingById(listingId);
        return line == null ? UsListingId.NotFound(listingId)
            : line.Active ? null
            : $"{UsListingId.Describe(stock.Name, line)}: it no longer trades, so it has no {what}.";
    }

    /// <summary>The US listing a request names by its ID, or null for a ticker and for an ID no US listing has.</summary>
    public static async Task<NamedUsLine> LineOf(
        this IRetiredTickerSource source,
        EquityIssuerRepository issuers,
        string requested
    )
    {
        if (!UsListingId.TryParse(requested, out var listingId))
            return null;
        var (stock, line) = await issuers.ResolveUsListingById(listingId);
        return line == null
            ? null
            : new NamedUsLine(stock, line, await source.DaysOf(issuers, line));
    }

    // By the host where it knows better, else by the recorded dates.
    private static async Task<UsListingDays> DaysOf(
        this IRetiredTickerSource source,
        EquityIssuerRepository issuers,
        EquityListing listing
    )
    {
        var days = await issuers.GetOwnDays(listing);
        return source is IUsListingDaysSource host && await host.OwnDays(listing) is { } known
            ? days with
            {
                From = known.From,
                Through = known.Through,
            }
            : days;
    }

    /// <summary>
    /// The retired answer after the tool's own miss, or <c>null</c> without a source. A <c>MIC:TICKER</c> symbol
    /// names a venue, never a retired US ticker, so it never reaches the source.
    /// </summary>
    public static async Task<RetiredTickerMatch> AfterMiss(
        this IRetiredTickerSource source,
        string ticker,
        RetiredTickerRead read
    ) => !IsBareTicker(source, ticker) ? null : await source.Resolve(ticker, read);

    /// <summary>The live-only refusal after the tool's own miss, or <c>null</c> without a source.</summary>
    public static async Task<string> LiveOnlyMiss(
        this IRetiredTickerSource source,
        string ticker,
        string what
    ) => !IsBareTicker(source, ticker) ? null : await source.DescribeLiveOnlyMiss(ticker, what);

    /// <summary>The answer led by the match's note; unchanged without one.</summary>
    public static string Lead(this RetiredTickerMatch match, string answer) =>
        match is { Note: { } note }
            ? $"{note}{Environment.NewLine}{Environment.NewLine}{answer}"
            : answer;

    private static bool IsBareTicker(IRetiredTickerSource source, string ticker) =>
        source != null
        && !string.IsNullOrWhiteSpace(ticker)
        && !EquityListingSymbol.TryParse(ticker, out _, out _);
}
