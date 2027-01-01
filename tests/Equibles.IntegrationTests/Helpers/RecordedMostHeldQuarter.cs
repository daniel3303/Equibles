using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Sec.Data.Models;
using Equibles.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// The 13F lines fourteen filers reported for 30 June and 30 September 2026 in nine issuers: two
/// trusts of many funds, two single-fund trusts, a third trust whose funds split 3 for 1, a bank
/// with listed notes, a company with two share classes, one with a single line and one that split
/// 4 for 1. Among the filers are amended books, first 13Fs, two that filed nothing for September,
/// option legs and principal amounts. The dates can be moved into an open filing window.
/// </summary>
public sealed class RecordedMostHeldQuarter
{
    public static readonly DateOnly June = new(2026, 6, 30);
    public static readonly DateOnly September = new(2026, 9, 30);

    private readonly Dictionary<string, EquityIssuer> _issuers;
    private readonly List<object> _entities = [];

    public DateOnly Previous { get; }
    public DateOnly Current { get; }

    public RecordedMostHeldQuarter(DateOnly? previous = null, DateOnly? current = null)
    {
        Previous = previous ?? June;
        Current = current ?? September;
        _issuers = new[]
        {
            Issuer(
                "1100663",
                "iShares Trust",
                "AAXJ",
                products: ["AAXJ", "IVV", "AGG", "IWM", "EFA", "IJH", "DGRO", "ITOT", "IBDR"]
            ),
            Issuer(
                "36405",
                "Vanguard Index Funds",
                "VB",
                products: ["VB", "VOO", "VTI", "VUG", "VNQ"]
            ),
            Issuer("884394", "SPDR S&P 500 ETF Trust", "SPY", products: ["SPY"]),
            Issuer("1067839", "Invesco QQQ Trust, Series 1", "QQQ", products: ["QQQ"]),
            Issuer("1493580", "BNY Mellon ETF Trust", "BKAG", products: ["BKAG", "BKLC", "BKIE"]),
            Issuer("927971", "Bank of Montreal", "BMO", products: ["FNGU", "BULZ", "GDXU"]),
            Issuer("1652044", "Alphabet Inc.", "GOOGL", secondary: ["GOOG"]),
            Issuer("1045810", "NVIDIA Corp", "NVDA"),
            Issuer("1535527", "CrowdStrike Holdings, Inc.", "CRWD"),
        }.ToDictionary(issuer => issuer.Presentation.Listing.Ticker);
        // The fund matured in December, after both quarters.
        Listing("IBDR").Active = false;
        _entities.AddRange(_issuers.Values);

        Series("iShares Core S&P 500 ETF", "IVV");
        Series("iShares Core U.S. Aggregate Bond ETF", "AGG");
        Series("iShares Russell 2000 ETF", "IWM");
        Series("iShares MSCI EAFE ETF", "EFA");
        Series("iShares Core S&P Mid-Cap ETF", "IJH");
        Series("iShares Core Dividend Growth ETF", "DGRO");
        Series("VANGUARD 500 INDEX FUND", "VOO", "VFIAX", "VFFSX", "VFINX");
        Series("VANGUARD MORNINGSTAR TOTAL STOCK MARKET INDEX FUND", "VTI", "VTSAX", "VTSMX");
        Series("VANGUARD MORNINGSTAR SMALL-CAP INDEX FUND", "VB", "NAESX", "VSMAX");
        Series("BNY Mellon US Large Cap Core Equity ETF", "BKLC");
        Split("CRWD", new DateOnly(2026, 7, 2), 4);
        Split("BKLC", new DateOnly(2026, 7, 20), 3);
        Split("BKIE", new DateOnly(2026, 7, 20), 3);
        ReadPositions();
    }

    public IReadOnlyCollection<object> Entities => _entities;

    public EquityIssuer Issuer(string ticker) => _issuers[ticker];

    /// <summary>The live listing of a symbol, or the retired one no live listing took it from.</summary>
    public EquityListing Listing(string ticker) => Listing(_issuers.Values, ticker);

    public EquityListing Listing(string issuer, string ticker) =>
        Listing([_issuers[issuer]], ticker);

    private static EquityListing Listing(IEnumerable<EquityIssuer> issuers, string ticker) =>
        issuers
            .SelectMany(issuer => issuer.Securities)
            .SelectMany(security => security.Listings)
            .Where(listing => listing.Ticker == ticker)
            .OrderByDescending(listing => listing.Active)
            .First();

    /// <summary>Runs the worker's own rebuild of both quarters over the seeded rows.</summary>
    public async Task Rank(Func<EquiblesFinancialDbContext> context)
    {
        await Rank(context, Previous);
        await Rank(context, Current);
    }

    public static async Task Rank(Func<EquiblesFinancialDbContext> context, DateOnly quarter)
    {
        await using var scoped = context();
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(scoped);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);
        await new HoldingsAggregateRefreshService(
            scopes,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        ).RebuildQuarterAsync(quarter, CancellationToken.None);
    }

    private void ReadPositions()
    {
        var filers = new Dictionary<string, InstitutionalHolder>();
        var path = Path.Combine(
            AppContext.BaseDirectory,
            "TestAssets",
            "Holdings",
            "most-held-2026q3.csv"
        );
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            var cells = line.Split(',');
            if (!filers.TryGetValue(cells[0], out var filer))
                filers[cells[0]] = filer = new InstitutionalHolder
                {
                    Cik = cells[0],
                    Name = $"Filer {cells[0]}",
                };
            var filedFor = DateOnly.ParseExact(
                cells[1],
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture
            );
            var reportDate = filedFor == June ? Previous : Current;
            _entities.Add(
                new InstitutionalHolding
                {
                    Issuer = _issuers[cells[2]],
                    EquityIssuerId = _issuers[cells[2]].Id,
                    InstitutionalHolder = filer,
                    ReportDate = reportDate,
                    FilingDate = reportDate.AddDays(10),
                    ListedTicker = cells[3] == "" ? null : cells[3],
                    ShareType = Enum.Parse<ShareType>(cells[4]),
                    OptionType = cells[5] == "" ? null : Enum.Parse<OptionType>(cells[5]),
                    Shares = long.Parse(cells[6], CultureInfo.InvariantCulture),
                    Value = long.Parse(cells[7], CultureInfo.InvariantCulture),
                    IsAmendment = bool.Parse(cells[8]),
                    InvestmentDiscretion = InvestmentDiscretion.Sole,
                    FilingType = FilingType.Form13F,
                    AccessionNumber = $"{cells[0]}-{cells[1]}",
                }
            );
        }
    }

    private void Series(string name, params string[] classTickers)
    {
        var issuer = Listing(classTickers[0]).Security.Issuer;
        _entities.Add(
            new FundSeries
            {
                IdentityKey = $"cs:{issuer.Id}:{classTickers[0]}",
                Slug = classTickers[0].ToLowerInvariant(),
                SeriesId = classTickers[0],
                SeriesName = name,
                RegistrantName = issuer.Name,
                Issuer = issuer,
                EquityIssuerId = issuer.Id,
                ClassTickers = [.. classTickers],
                LatestNportFilingId = Guid.NewGuid(),
            }
        );
    }

    private void Split(string ticker, DateOnly effective, int ratio) =>
        _entities.Add(
            new StockSplit
            {
                Issuer = Listing(ticker).Security.Issuer,
                Listing = Listing(ticker),
                PriceSeriesTicker = ticker,
                EffectiveDate = Previous.AddDays(effective.DayNumber - June.DayNumber),
                Numerator = ratio,
                Denominator = 1,
                Source = StockSplitSource.ChartFeed,
            }
        );

    private static EquityIssuer Issuer(
        string cik,
        string name,
        string ticker,
        List<string> products = null,
        List<string> secondary = null
    ) =>
        EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            Cik: cik,
            SecondaryTickers: secondary,
            ReferenceTickers: products
        );
}
