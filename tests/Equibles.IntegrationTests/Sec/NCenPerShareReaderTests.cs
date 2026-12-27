using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.TestSupport;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class NCenPerShareReaderTests : IAsyncLifetime
{
    private readonly ParadeDbFixture _fixture;
    private readonly EquiblesFinancialDbContext _db;
    private readonly NCenPerShareReader _reader;
    private readonly EquityIssuer _owner = EquityIssuerSeed.Create(
        Ticker: "FUND",
        Cik: "0001521404"
    );
    private static readonly DateOnly Period = new(2022, 12, 31);

    public NCenPerShareReaderTests(ParadeDbFixture fixture)
    {
        _fixture = fixture;
        _db = fixture.CreateDbContext();
        _reader = NCenTestReader.Create(_db);
        _owner.Securities.Single().SecurityType = EquitySecurityKind.ClosedEndFund;
        _db.Add(_owner);
    }

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    [Fact]
    public async Task Standalone_RequiresPrimaryTypeOwnerPeriodAndSingleSerieslessFund()
    {
        // The primary XML identifies N-2 even though SEC's quarterly registrant row says N-1A.
        const string original = "0001145549-23-016546";
        var report = AddReport(original, nav: 14.26m, price: 12.68m);
        report.InvestmentCompanyType = "N-1A";
        report.Funds.Single().IsSuperseded = true;
        AddReport("amended", nav: 14.27m, price: null, amendment: true);
        AddReport("wrong-owner", cik: "999");
        AddReport("other-series").TotalSeries = 2;
        AddReport("wrong-period").ReportEndingPeriod = Period.AddDays(-1);
        AddReport("wrong-type", primaryType: "N-1A");
        AddReport("wrong-accession").Funds.Single().AccessionNumber = original;
        AddReport("series", seriesId: "S000029069");
        _owner.SecondaryCiks = ["0000012345", "bad-cik"];
        AddReport("previous-owner", cik: "12345");
        AddReport("invalid", cik: "bad-cik");
        AddProfile("standalone-fund", "");
        await _db.SaveChangesAsync();

        var values = await _reader.GetForFund(
            _owner.Id,
            "standalone-fund",
            [
                original,
                "amended",
                "wrong-owner",
                "other-series",
                "wrong-period",
                "wrong-type",
                "wrong-accession",
                "series",
                "previous-owner",
                "invalid",
            ]
        );

        values.Keys.Should().BeEquivalentTo([original, "amended", "previous-owner"]);
        values[original].NavPerShare.Should().Be(14.26m);
        values[original].MarketPricePerShare.Should().Be(12.68m);
        values["amended"].NavPerShare.Should().Be(14.27m);
        values["amended"].MarketPricePerShare.Should().BeNull();
        values["amended"].PremiumOrDiscountPercent.Should().BeNull();
    }

    [Fact]
    public async Task Standalone_SinglePricedFundBesideAnUnpricedSeries_IsAmbiguous()
    {
        const string accession = "0001752724-20-257708";
        _owner.Cik = "0001622148";
        var report = AddReport(
            accession,
            cik: "1622148",
            nav: 9.45m,
            price: 6.02m,
            period: new DateOnly(2020, 9, 30)
        );
        report.Funds.Add(Fund(report, "S000063416", null, null));
        await _db.SaveChangesAsync();

        (await _reader.GetForListing(_owner.Id, "FUND", [accession])).Should().BeEmpty();
    }

    [Fact]
    public async Task Series_MatchesOnlyItsOwnUniqueRowByListingOrIdentifier()
    {
        const string seriesId = "S000029069";
        AddProfile("first-profile", seriesId, "FUND");
        AddProfile("sibling-profile", "S000042102", "SIB");
        var match = AddReport("match", seriesId: seriesId);
        match.Funds.Add(Fund(match, "S000042102", 80m, 90m));
        AddReport("unknown");
        AddReport("sibling", seriesId: "S000042102");
        AddReport("wrong-cik", seriesId: seriesId, cik: "12345");
        AddReport("wrong-date", seriesId: seriesId).ReportEndingPeriod = Period.AddDays(1);
        var duplicate = AddReport("duplicate", seriesId: seriesId);
        duplicate.Funds.Add(Fund(duplicate, seriesId, 20m, 25m));
        await _db.SaveChangesAsync();

        string[] accessions =
        [
            "match",
            "unknown",
            "sibling",
            "wrong-cik",
            "wrong-date",
            "duplicate",
        ];
        var listed = await _reader.GetForListing(_owner.Id, "FUND", accessions);
        var profile = await _reader.GetForFund(_owner.Id, "first-profile", accessions);
        var exact = await _reader.GetForFund(_owner.Id, seriesId, accessions);

        listed.Keys.Should().Equal("match");
        listed["match"].NavPerShare.Should().Be(10m);
        profile.Should().BeEquivalentTo(listed);
        exact.Should().BeEquivalentTo(listed);
        (await _reader.GetForFund(_owner.Id, "unknown-id", accessions)).Should().BeEmpty();
        (await _reader.GetForListing(_owner.Id, "SIB", accessions)).Should().BeEmpty();
    }

    [Fact]
    public async Task Listing_CompetingClaimsCannotFallBackToTheStandalonePair()
    {
        AddReport("annual");
        AddProfile("first-profile", "S000029069", "FUND");
        AddProfile("second-profile", "S000042102", "FUND");
        await _db.SaveChangesAsync();

        (await _reader.GetForListing(_owner.Id, "FUND", ["annual"])).Should().BeEmpty();
        (await _reader.GetForFund(_owner.Id, "FUND", ["annual"])).Should().BeEmpty();
    }

    [Fact]
    public async Task Listing_CountsDistinctCommonSecuritiesAndIgnoresRetiredLines()
    {
        AddReport("annual");
        var security = _owner.Securities.Single();
        security.Listings.Add(new EquityListing { Ticker = "SECOND", MarketCountryCode = "US" });
        var other = new EquitySecurity
        {
            EquityIssuerId = _owner.Id,
            SecurityType = EquitySecurityKind.ClosedEndFund,
            Listings =
            [
                new EquityListing
                {
                    Ticker = "OTHER",
                    MarketCountryCode = "US",
                    Active = false,
                },
            ],
        };
        _db.Add(other);
        await _db.SaveChangesAsync();

        var same = await _reader.GetForListing(_owner.Id, "SECOND", ["annual"]);
        same["annual"].NavPerShare.Should().Be(10m);

        other.Listings.Single().Active = true;
        await _db.SaveChangesAsync();
        (await _reader.GetForListing(_owner.Id, "FUND", ["annual"])).Should().BeEmpty();
    }

    [Theory]
    [InlineData(EquitySecurityKind.Unknown, null)]
    [InlineData(EquitySecurityKind.OrdinaryShare, null)]
    [InlineData(EquitySecurityKind.PreferredShare, "Common Stock")]
    [InlineData(EquitySecurityKind.ExchangeTradedNote, "Common Stock")]
    [InlineData(EquitySecurityKind.ClosedEndFund, "Series A Preferred Shares")]
    [InlineData(EquitySecurityKind.ClosedEndFund, "Senior Notes")]
    public async Task Listing_RequiresExactUncontradictedCommonShares(
        EquitySecurityKind kind,
        string registeredTitle
    )
    {
        AddReport("annual");
        var security = _owner.Securities.Single();
        security.SecurityType = kind;
        security.RegistrationType = ListedSecurityType.CommonShares;
        security.RegistrationTitle = "Common Stock";
        security.Listings.Add(new EquityListing { Ticker = "SECOND", MarketCountryCode = "US" });
        Register("FUND", "Common Stock");
        if (registeredTitle != null)
            Register("SECOND", registeredTitle);
        await _db.SaveChangesAsync();

        (await _reader.GetForListing(_owner.Id, "SECOND", ["annual"])).Should().BeEmpty();
    }

    private void Register(string symbol, string title) =>
        _db.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = _owner.Id,
                TradingSymbol = symbol,
                Title = title,
            }
        );

    private void AddProfile(string slug, string seriesId, string ticker = null) =>
        _db.Add(
            new FundSeries
            {
                EquityIssuerId = _owner.Id,
                LatestNportFilingId = Guid.NewGuid(),
                IdentityKey = $"cs:{_owner.Id}:{seriesId}",
                SeriesId = seriesId,
                Slug = slug,
                Ticker = ticker,
                ClassTickers = ticker == null ? [] : [ticker],
            }
        );

    private NCenRegistrantReport AddReport(
        string accession,
        string seriesId = null,
        string cik = "1521404",
        decimal? nav = 10m,
        decimal? price = 11m,
        string primaryType = "N-2",
        bool amendment = false,
        DateOnly? period = null
    )
    {
        var filing = new NCenFiling
        {
            EquityIssuerId = _owner.Id,
            AccessionNumber = accession,
            ReportEndingPeriod = period ?? Period,
            InvestmentCompanyType = primaryType,
            IsAmendment = amendment,
        };
        var report = new NCenRegistrantReport
        {
            AccessionNumber = accession,
            RegistrantCik = cik,
            ReportEndingPeriod = period ?? Period,
            InvestmentCompanyType = "N-2",
            IsAmendment = amendment,
        };
        report.Funds.Add(Fund(report, seriesId, nav, price));
        _db.AddRange(filing, report);
        return report;
    }

    private static NCenFundReport Fund(
        NCenRegistrantReport report,
        string seriesId,
        decimal? nav,
        decimal? price
    ) =>
        new()
        {
            FundId = $"{report.AccessionNumber}_{report.Funds.Count}",
            AccessionNumber = report.AccessionNumber,
            RegistrantCik = report.RegistrantCik,
            ReportEndingPeriod = report.ReportEndingPeriod,
            SeriesId = seriesId,
            NavPerShare = nav,
            MarketPricePerShare = price,
        };
}
