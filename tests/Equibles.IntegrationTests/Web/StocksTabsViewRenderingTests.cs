using System.Net;
using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Xunit;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// Completes the in-process Razor coverage seam for the Stocks area: the
/// holdings tab, insider-trading tab and holder-detail views render only when
/// their tab data is present, so they were 0%. Each test seeds the minimum
/// graph (stock + holder/holding or insider owner/transaction), GETs the route,
/// and asserts on the row HTML the populated path emits.
/// </summary>
[Collection(WebHostCollection.Name)]
public class StocksTabsViewRenderingTests
{
    private const string Ticker = "AAPL";
    private const string HolderCik = "0001067983";

    private readonly WebHostFixture _fixture;

    public StocksTabsViewRenderingTests(WebHostFixture fixture) => _fixture = fixture;

    private async Task SeedHoldingsGraph()
    {
        await _fixture.ResetAndSeedAsync(async db =>
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000320193",
                Ticker: Ticker,
                Name: "Apple Inc."
            );
            var holder = new InstitutionalHolder { Cik = HolderCik, Name = "Berkshire Hathaway" };
            db.AddRange(stock, holder);
            db.AddRange(
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder.Id,
                    FilingDate = new DateOnly(2026, 1, 31),
                    ReportDate = new DateOnly(2025, 12, 31),
                    Shares = 1_000_000,
                    Value = 50_000_000,
                },
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder.Id,
                    FilingDate = new DateOnly(2025, 10, 31),
                    ReportDate = new DateOnly(2025, 9, 30),
                    Shares = 900_000,
                    Value = 42_000_000,
                }
            );
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task GetStocksHoldings_WithSeededInstitutionalHolding_RendersHoldingsTab()
    {
        await SeedHoldingsGraph();

        var response = await _fixture.Client.GetAsync($"/Stocks/{Ticker}/Holdings");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("Berkshire Hathaway", "the holdings tab lists the holder");
    }

    [Fact]
    public async Task GetStocksHolderDetail_WithSeededHolding_RendersHolderView()
    {
        await SeedHoldingsGraph();

        var response = await _fixture.Client.GetAsync($"/Stocks/{Ticker}/Holders/{HolderCik}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("Berkshire Hathaway", "the holder-detail view renders the holder");
        html.Should().Contain(Ticker, "the holder-detail view renders the stock ticker");
    }

    [Fact]
    public async Task GetStocksInsiderTrading_WithSeededTransaction_RendersInsiderTab()
    {
        await _fixture.ResetAndSeedAsync(async db =>
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000320193",
                Ticker: Ticker,
                Name: "Apple Inc."
            );
            var owner = new InsiderOwner
            {
                OwnerCik = "0001214156",
                Name = "Cook Timothy D",
                IsOfficer = true,
                OfficerTitle = "CEO",
            };
            db.AddRange(stock, owner);
            db.Add(
                new InsiderTransaction
                {
                    EquityIssuerId = stock.Id,
                    InsiderOwnerId = owner.Id,
                    FilingDate = new DateOnly(2026, 1, 5),
                    TransactionDate = new DateOnly(2026, 1, 2),
                    Shares = 50_000,
                    PricePerShare = 190.25m,
                    SharesOwnedAfter = 3_000_000,
                    SecurityTitle = "Common Stock",
                    AccessionNumber = "0001214156-26-000001",
                }
            );
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.GetAsync($"/stocks/{Ticker}/insider-trading");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("Cook Timothy D", "the insider-trading tab lists the insider");
    }

    [Fact]
    public async Task GetStocksProposedSales_WithSeededForm144_RendersProposedSalesTab()
    {
        await _fixture.ResetAndSeedAsync(async db =>
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000320193",
                Ticker: Ticker,
                Name: "Apple Inc."
            );
            db.Add(stock);
            db.Add(
                new Form144Filing
                {
                    EquityIssuerId = stock.Id,
                    AccessionNumber = "0001921094-26-000555",
                    FilingDate = new DateOnly(2026, 5, 27),
                    SellerName = "Levinson Arthur D",
                    RelationshipToIssuer = "Director",
                    SecurityClassTitle = "Common",
                    BrokerName = "Charles Schwab & Co., Inc.",
                    SharesToBeSold = 50_000,
                    AggregateMarketValue = 15_551_085.00m,
                    SharesOutstanding = 14_687_356_000,
                    ApproxSaleDate = new DateOnly(2026, 5, 27),
                    SecuritiesExchangeName = "NASDAQ",
                }
            );
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.GetAsync($"/stocks/{Ticker}/proposed-sales");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("Levinson Arthur D", "the proposed-sales tab lists the seller");
        html.Should().Contain("Proposed Sales", "the section tab is labelled");
    }

    [Fact]
    public async Task GetStocksExemptOfferings_WithSeededFormD_RendersExemptOfferingsTab()
    {
        await _fixture.ResetAndSeedAsync(async db =>
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000320193",
                Ticker: Ticker,
                Name: "Apple Inc."
            );
            db.Add(stock);
            db.Add(
                new FormDFiling
                {
                    EquityIssuerId = stock.Id,
                    AccessionNumber = "0002058722-25-000001",
                    FilingDate = new DateOnly(2025, 2, 28),
                    IsAmendment = false,
                    EntityName = "AJ Boulder Fund LLC",
                    EntityType = "Limited Liability Company",
                    JurisdictionOfInc = "DELAWARE",
                    IndustryGroup = "Pooled Investment Fund",
                    FederalExemptions = "06b, 3C, 3C.7",
                    TotalOfferingAmount = null,
                    IsOfferingAmountIndefinite = true,
                    TotalAmountSold = 0,
                    TotalRemaining = null,
                    IsRemainingIndefinite = true,
                    MinimumInvestmentAccepted = 0,
                    TotalNumberAlreadyInvested = 0,
                }
            );
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.GetAsync($"/stocks/{Ticker}/exempt-offerings");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.Should()
            .Contain("Pooled Investment Fund", "the exempt-offerings tab lists the industry");
        html.Should().Contain("Indefinite", "an indefinite offering amount renders as text");
        html.Should().Contain("Exempt Offerings", "the section tab is labelled");
    }

    [Fact]
    public async Task GetStocksFundOperations_WithSeededNCen_RendersFundOperationsTab()
    {
        await _fixture.ResetAndSeedAsync(async db =>
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000320193",
                Ticker: Ticker,
                Name: "Apple Inc."
            );
            db.Add(stock);
            db.Add(
                new NCenFiling
                {
                    EquityIssuerId = stock.Id,
                    AccessionNumber = "0000065433-24-000002",
                    FilingDate = new DateOnly(2025, 1, 15),
                    IsAmendment = false,
                    RegistrantName = "MEXICO FUND INC",
                    InvestmentCompanyType = "N-2",
                    InvestmentCompanyFileNumber = "811-02409",
                    State = "US-MD",
                    Country = "US",
                    ReportEndingPeriod = new DateOnly(2024, 10, 31),
                    ServiceProviders =
                    [
                        new NCenServiceProvider
                        {
                            ProviderType = NCenServiceProviderType.InvestmentAdviser,
                            Name = "Impulsora del Fondo Mexico SC",
                            Country = "MX",
                        },
                    ],
                }
            );
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.GetAsync($"/stocks/{Ticker}/fund-operations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("811-02409", "the fund-operations tab lists the file number");
        html.Should()
            .Contain("Impulsora del Fondo Mexico SC", "the tab lists the service provider");
        html.Should().Contain("Investment Adviser", "the provider's role is labelled");
        html.Should().Contain("Fund Operations", "the section tab is labelled");
    }

    [Fact]
    public async Task GetStocksFundHoldings_WithSeededNport_RendersFundHoldingsTab()
    {
        await _fixture.ResetAndSeedAsync(async db =>
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000320193",
                Ticker: Ticker,
                Name: "Apple Inc."
            );
            db.Add(stock);
            db.Add(
                new NportFiling
                {
                    EquityIssuerId = stock.Id,
                    AccessionNumber = "0000036405-25-000002",
                    FilingDate = new DateOnly(2025, 1, 31),
                    IsAmendment = false,
                    RegistrantName = "VANGUARD INDEX FUNDS",
                    SeriesName = "Vanguard 500 Index Fund",
                    SeriesId = "S000002277",
                    ReportPeriodDate = new DateOnly(2024, 12, 31),
                    ReportPeriodEnd = new DateOnly(2025, 12, 31),
                    TotalAssets = 1_200_000_000m,
                    TotalLiabilities = 50_000_000m,
                    NetAssets = 1_150_000_000m,
                    Holdings =
                    [
                        new NportHolding
                        {
                            Name = "Microsoft Corp",
                            Cusip = "594918104",
                            Balance = 250000m,
                            Units = "NS",
                            Currency = "USD",
                            ValueUsd = 100_000_000m,
                            PercentValue = 8.7m,
                            PayoffProfile = "Long",
                            AssetCategory = "EC",
                            InvestmentCountry = "US",
                        },
                    ],
                }
            );
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.GetAsync($"/stocks/{Ticker}/fund-holdings");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("Vanguard 500 Index Fund", "the fund-holdings tab names the series");
        html.Should().Contain("Microsoft Corp", "the tab lists the holding");
        html.Should().Contain("594918104", "the tab lists the holding CUSIP");
        html.Should().Contain("Fund Holdings", "the section tab is labelled");
        html.Should().NotContain("Debt terms", "no listed position states any");
        html.Should().Contain("terms have not been read for any of the rows shown");
    }

    [Fact]
    public async Task GetStocksFundHoldings_WithAStatedDebtSection_RendersItsEncodedTerms()
    {
        await _fixture.ResetAndSeedAsync(async db =>
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000320193",
                Ticker: Ticker,
                Name: "Apple Inc."
            );
            db.Add(stock);
            db.Add(
                new NportFiling
                {
                    EquityIssuerId = stock.Id,
                    AccessionNumber = "0000036405-25-000003",
                    FilingDate = new DateOnly(2025, 1, 31),
                    ReportPeriodDate = new DateOnly(2024, 12, 31),
                    ReportPeriodEnd = new DateOnly(2025, 12, 31),
                    Holdings =
                    [
                        new NportHolding
                        {
                            Name = "Filed loan",
                            ValueUsd = 2m,
                            DebtSectionStated = true,
                            DebtCouponKind = "<b>x</b>",
                            DebtAnnualizedRate = 0.750m,
                            DebtInDefault = true,
                        },
                        new NportHolding
                        {
                            Name = "Plain share",
                            ValueUsd = 1m,
                            DebtSectionStated = false,
                        },
                    ],
                }
            );
            await Task.CompletedTask;
        });

        var html = await _fixture.Client.GetStringAsync($"/stocks/{Ticker}/fund-holdings");

        html.Should().Contain("Debt terms</th>");
        html.Should()
            .Contain(
                "maturity unknown, coupon &lt;b&gt;x&lt;/b&gt;, annualized rate 0.75%, default Y, arrears unknown, in kind unknown"
            );
        html.Should().Contain("no debt section");
        html.Should().NotContain("have not been read");
    }

    [Fact]
    public async Task GetStocksFundHoldings_ReadAndUnreadRowsTogether_SaysWhichIsWhich()
    {
        await _fixture.ResetAndSeedAsync(async db =>
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000320193",
                Ticker: Ticker,
                Name: "Apple Inc."
            );
            db.Add(stock);
            db.Add(
                new NportFiling
                {
                    EquityIssuerId = stock.Id,
                    AccessionNumber = "0000036405-25-000004",
                    FilingDate = new DateOnly(2025, 1, 31),
                    ReportPeriodDate = new DateOnly(2024, 12, 31),
                    ReportPeriodEnd = new DateOnly(2025, 12, 31),
                    Holdings =
                    [
                        new NportHolding
                        {
                            Name = "Plain share",
                            ValueUsd = 2m,
                            DebtSectionStated = false,
                        },
                        new NportHolding { Name = "Older row", ValueUsd = 1m },
                    ],
                }
            );
            await Task.CompletedTask;
        });

        var html = await _fixture.Client.GetStringAsync($"/stocks/{Ticker}/fund-holdings");

        html.Should().Contain("Debt terms</th>");
        var rows = html.Split("<tr>");
        rows.Should()
            .ContainSingle(row => row.Contains("Plain share"))
            .Which.Should()
            .Contain("no debt section</td>")
            .And.NotContain("not read</td>");
        rows.Should()
            .ContainSingle(row => row.Contains("Older row"))
            .Which.Should()
            .Contain("not read</td>");
        html.Should().Contain("not been read for 1 of the 2 rows shown");
    }
}
