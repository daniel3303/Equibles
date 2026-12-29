using System.Globalization;
using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>
/// The spelling of a retired US line whose bare ticker may name another company now: the ticker and the day the line was
/// delisted, <c>LO@2015-06-15</c>. A caller may give the year alone (<c>LO@2015</c>), which names a line only while one
/// line of the ticker was delisted that year, so it is never printed. No ticker and no <c>MIC:TICKER</c> can hold the
/// separator, and a URL path segment carries it unescaped.
/// </summary>
public sealed record DatedUsSymbol
{
    public const char Separator = '@';

    private const string DateFormat = "yyyy-MM-dd";
    private const int YearLength = 4;

    private DatedUsSymbol(string ticker, int year, DateOnly? delistedOn)
    {
        Ticker = ticker;
        Year = year;
        DelistedOn = delistedOn;
    }

    public string Ticker { get; }

    public int Year { get; }

    /// <summary>The delisting date, null when the caller gave the year alone.</summary>
    public DateOnly? DelistedOn { get; }

    /// <summary>The US lines that have a dated symbol: retired, with a delisting date, of a company still on record.</summary>
    public static readonly Expression<Func<EquityListing, bool>> HasOne = line =>
        line.MarketCountryCode == "US"
        && !line.Active
        && line.DelistedOn != null
        && line.Security.Issuer.Presentation != null;

    public static bool TryParse(string symbol, out DatedUsSymbol parsed)
    {
        parsed = null;
        var trimmed = symbol?.Trim() ?? "";
        var separator = trimmed.IndexOf(Separator);
        if (separator <= 0 || char.IsWhiteSpace(trimmed[separator - 1]))
            return false;
        var ticker = TickerNormalizer.NormalizeListed(trimmed[..separator]);
        var date = trimmed[(separator + 1)..];
        if (ticker == null)
            return false;

        if (
            DateOnly.TryParseExact(
                date,
                DateFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var delistedOn
            )
        )
            parsed = new DatedUsSymbol(ticker, delistedOn.Year, delistedOn);
        else if (
            date.Length == YearLength
            && int.TryParse(date, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            && year > 0
        )
            parsed = new DatedUsSymbol(ticker, year, null);
        return parsed != null;
    }

    /// <summary>The dated symbol of a retired US line, or null for any other line and for one with no delisting date.</summary>
    public static string Of(EquityListing line) =>
        line is { MarketCountryCode: "US", Active: false, DelistedOn: { } delistedOn }
            ? Of(line.Ticker, delistedOn)
            : null;

    public static string Of(string ticker, DateOnly delistedOn) =>
        $"{ticker}{Separator}{delistedOn.ToString(DateFormat, CultureInfo.InvariantCulture)}";

    /// <summary>Whether a line delisted on <paramref name="day"/> fits the date or the year asked for.</summary>
    public bool Fits(DateOnly day) => DelistedOn is { } asked ? day == asked : day.Year == Year;

    public override string ToString() =>
        DelistedOn is { } day
            ? Of(Ticker, day)
            : $"{Ticker}{Separator}{Year.ToString("0000", CultureInfo.InvariantCulture)}";
}
