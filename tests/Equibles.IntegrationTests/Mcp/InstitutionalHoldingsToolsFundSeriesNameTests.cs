using System.Data.Common;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Intelligence.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Captures;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A multi-series trust files every fund under one issuer, so a holding line names the fund whose
/// series claims the listed ticker, and leaves the name unknown where no single series does.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InstitutionalHoldingsToolsFundSeriesNameTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly Quarter = new(2024, 12, 31);
    private static readonly DateOnly PriorQuarter = new(2024, 9, 30);
    private static int _annualReportSequence;

    [Fact]
    public async Task HoldingLines_OfAMultiSeriesTrust_NameEachFund()
    {
        var trust = EquityIssuerSeed.Create(
            Ticker: "AAAF",
            Name: "Umbrella Trust",
            Cik: "0000000501",
            SecondaryTickers: ["BBBF"]
        );
        var other = EquityIssuerSeed.Create(Ticker: "ZZZF", Name: "Other Trust", Cik: "0000000502");
        var first = new InstitutionalHolder { Cik = "601", Name = "First Manager" };
        var second = new InstitutionalHolder { Cik = "602", Name = "Second Manager" };
        DbContext.AddRange(trust, other, first, second);
        DbContext.AddRange(
            Series(trust, "S000000001", "Alpha Growth Fund", "AAAF"),
            Series(trust, "S000000002", "Beta Income Fund", "BBBF", "BBBF-I"),
            Series(trust, "S000000003", "Gamma One Fund", "CCCF"),
            Series(trust, "S000000004", "Gamma Two Fund", "CCCF"),
            Series(other, "S000000005", "Foreign Claim Fund", "DDDF", "BBBF")
        );
        foreach (var holder in new[] { first, second })
        foreach (var quarter in new[] { PriorQuarter, Quarter })
        foreach (var ticker in new[] { null, "BBBF", "CCCF", "DDDF", "EEEF" })
            DbContext.Add(Holding(trust, holder, quarter, ticker));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        using var scope = McpResultCapture.Begin();
        var portfolio = await Sut().GetInstitutionPortfolio("601");
        var capture = scope.Get<InstitutionPortfolioCapture>();
        var activity = await Sut().GetInstitutionQuarterlyActivity("601");
        var overlap = await Sut().CompareInstitutionPortfolios("601", "602");
        var consensus = await Sut().GetInstitutionConsensusHoldings(["601", "602"]);

        foreach (var answer in new[] { portfolio, activity, overlap, consensus })
            answer
                .Should()
                .Contain("| AAAF | Alpha Growth Fund |")
                .And.Contain("| BBBF | Beta Income Fund |")
                .And.Contain("| CCCF | — |", "two series claim the ticker")
                .And.Contain("| DDDF | — |", "another issuer's series claims it")
                .And.Contain("| EEEF | — |", "no series claims the ticker");

        capture.Rows.Should().HaveCount(5);
        foreach (var row in capture.Rows)
            portfolio.Should().Contain($"| {row.ListedTicker} | {row.CompanyName ?? "—"} |");
        capture.Rows.Single(row => row.ListedTicker == "EEEF").CompanyName.Should().BeNull();

        var beta = UsEquityDirectory.GetOrAddListing(trust, "BBBF");
        var host = new ProductNames(
            new Dictionary<Guid, string> { [beta.Id] = "Verified Beta Fund" }
        );
        (await Sut(productNames: host).GetInstitutionPortfolio("601"))
            .Should()
            .Contain("| BBBF | Verified Beta Fund |")
            .And.Contain("| AAAF | Alpha Growth Fund |");
    }

    [Fact]
    public async Task GetInstitutionPortfolio_CompanyDisplayNamesKeepTheSeriesAndCardLabels()
    {
        var trust = EquityIssuerSeed.Create(
            Ticker: "AAAF",
            Name: "UMBRELLA TRUST",
            Cik: "0000000501"
        );
        var company = EquityIssuerSeed.Create(Ticker: "ACME", Name: "ACME INC", Cik: "0000000502");
        var holder = new InstitutionalHolder { Cik = "601", Name = "FIRST MANAGER" };
        DbContext.AddRange(trust, company, holder);
        DbContext.AddRange(
            Series(trust, "S000000001", "Alpha Growth Fund", "AAAF"),
            Holding(trust, holder, Quarter, "AAAF"),
            Holding(company, holder, Quarter, "ACME")
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var issuerRequest = new DisplayNameRequest.Company(company.Id, company.Name);
        var holderRequest = new DisplayNameRequest.InstitutionalHolder(holder.Cik, holder.Name);
        var source = Substitute.For<IDisplayNameSource>();
        source
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<DisplayNameRequest, string>
                {
                    [issuerRequest] = "Acme Inc.",
                    [holderRequest] = "First Manager",
                    [new DisplayNameRequest.Company(trust.Id, trust.Name)] = "Umbrella Trust",
                }
            );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(displayNameSource: source).GetInstitutionPortfolio(holder.Cik);

        var capture = scope.Get<InstitutionPortfolioCapture>();
        capture.HolderName.Should().Be("First Manager");
        capture.Holder.Name.Should().Be(holder.Name);
        var fund = capture.Rows.Single(row => row.ListedTicker == "AAAF");
        fund.CompanyName.Should().Be("Alpha Growth Fund");
        fund.FiledIssuerName.Should().Be(trust.Name);
        var equity = capture.Rows.Single(row => row.ListedTicker == "ACME");
        equity.CompanyName.Should().Be("Acme Inc.");
        equity.FiledIssuerName.Should().Be(company.Name);
        result
            .Should()
            .Contain("Portfolio of First Manager")
            .And.Contain("| AAAF | Alpha Growth Fund |")
            .And.Contain("| ACME | Acme Inc. |");
        await source
            .Received(1)
            .Resolve(
                Arg.Is<IReadOnlyCollection<DisplayNameRequest>>(items =>
                    items.Count == 2
                    && items.Contains(issuerRequest)
                    && items.Contains(holderRequest)
                ),
                Arg.Any<CancellationToken>()
            );
        source.ReceivedCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task GetInstitutionPortfolio_ProvedFundNameEqualToIssuer_IsNotADisplayName()
    {
        var fund = EquityIssuerSeed.Create(Ticker: "SOLO", Name: "Solo Trust", Cik: "0000000501");
        var holder = new InstitutionalHolder { Cik = "601", Name = "FIRST MANAGER" };
        DbContext.AddRange(fund, holder);
        DbContext.AddRange(
            Series(fund, "S000000001", "Solo Trust", "SOLO"),
            Holding(fund, holder, PriorQuarter, "SOLO"),
            Holding(fund, holder, Quarter, "SOLO")
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var fundRequest = new DisplayNameRequest.Company(fund.Id, fund.Name);
        var holderRequest = new DisplayNameRequest.InstitutionalHolder(holder.Cik, holder.Name);
        var source = Substitute.For<IDisplayNameSource>();
        source
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<DisplayNameRequest, string>
                {
                    [fundRequest] = "Renamed Trust",
                    [holderRequest] = "First Manager",
                }
            );

        var portfolio = await Sut(displayNameSource: source).GetInstitutionPortfolio(holder.Cik);
        var activity = await Sut(displayNameSource: source)
            .GetInstitutionQuarterlyActivity(holder.Cik);

        portfolio.Should().Contain("| SOLO | Solo Trust |").And.NotContain("Renamed Trust");
        activity.Should().Contain("| SOLO | Solo Trust |").And.NotContain("Renamed Trust");
        await source
            .Received(2)
            .Resolve(
                Arg.Is<IReadOnlyCollection<DisplayNameRequest>>(items =>
                    items.Count == 1 && items.Contains(holderRequest)
                ),
                Arg.Any<CancellationToken>()
            );
        source.ReceivedCalls().Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Portfolio_KeepsOrdinarySharesAndNamesOnlyVerifiedProducts(bool withHost)
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "ALFA",
            Name: "Alfa Investment Company",
            SecondaryTickers: ["ALFA-B"],
            ReferenceTickers: ["LIVE", "RETD", "MISS"]
        );
        var live = UsEquityDirectory.GetOrAddListing(issuer, "LIVE");
        var retired = UsEquityDirectory.GetOrAddListing(issuer, "RETD");
        var missing = UsEquityDirectory.GetOrAddListing(issuer, "MISS");
        retired.Active = false;
        retired.IsReferenceListed = false;
        var presentationFund = EquityIssuerSeed.Create(
            Ticker: "SOLO",
            Name: "Solo Trust",
            ReferenceTickers: ["SOLO"]
        );
        var foreign = EquityIssuerSeed.Create(Ticker: "MISS", ReferenceTickers: ["MISS"]);
        var holder = new InstitutionalHolder { Cik = "601", Name = "First Manager" };
        DbContext.AddRange(issuer, presentationFund, foreign, holder);
        foreach (var ticker in new[] { null, "ALFA-B", "LIVE", "RETD", "MISS" })
            DbContext.Add(Holding(issuer, holder, Quarter, ticker));
        DbContext.Add(Holding(presentationFund, holder, Quarter, null));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var names = new ProductNames(
            new Dictionary<Guid, string>
            {
                [live.Id] = "Alfa Live Note",
                [retired.Id] = "Alfa Retired Note",
                [foreign.Presentation.EquityListingId] = "Foreign Product",
                [issuer.Presentation.EquityListingId] = "Unrelated Source Name",
            }
        );
        var portfolio = await Sut(productNames: withHost ? names : null)
            .GetInstitutionPortfolio("601");

        portfolio
            .Should()
            .Contain("| ALFA | Alfa Investment Company |")
            .And.Contain("| ALFA-B | Alfa Investment Company |")
            .And.Contain(withHost ? "| LIVE | Alfa Live Note |" : "| LIVE | — |")
            .And.Contain(withHost ? "| RETD | Alfa Retired Note |" : "| RETD | — |")
            .And.Contain("| MISS | — |")
            .And.Contain("| SOLO | — |");
        if (withHost)
            names
                .Requests.Should()
                .ContainSingle()
                .Which.Should()
                .BeEquivalentTo(
                    new[]
                    {
                        live.Id,
                        retired.Id,
                        missing.Id,
                        presentationFund.Presentation.EquityListingId,
                    }
                );
    }

    [Fact]
    public async Task Resolve_UsesOnlyNewCurrentAnnualEvidenceOfTheOwnedSeries()
    {
        var trust = EquityIssuerSeed.Create(
            Ticker: "CURR",
            Name: "Umbrella Trust",
            Cik: "0000000501"
        );
        var foreign = EquityIssuerSeed.Create(Ticker: "OTHR", Name: "Other Trust", Cik: "502");
        var current = Series(trust, "S000000001", "Current Series");
        var competing = Series(trust, "S000000002", "Competing Series");
        var classListed = Series(trust, "S000000003", "Class-Listed Series", "CLAS");
        var superseded = AnnualReport(trust, current, Quarter, "AMND");
        superseded.Funds.Single().IsSuperseded = true;
        DbContext.AddRange(trust, foreign, current, competing, classListed);
        DbContext.AddRange(
            AnnualReport(trust, current, PriorQuarter, "PAST"),
            superseded,
            AnnualReport(trust, current, Quarter, "curr", "BOTH", "CLAS"),
            AnnualReport(trust, competing, Quarter, "BOTH"),
            AnnualReport(trust, classListed, Quarter, "ALTN"),
            AnnualReport(foreign, current, Quarter, "FRGN")
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var resolver = new HoldingNameResolver(
            new EquityIssuerRepository(DbContext),
            new FundSeriesRepository(DbContext)
        );
        var primary = new HolderSecurityKey(trust.Id, null);
        var explicitPrimary = new HolderSecurityKey(trust.Id, "CURR");
        var unproved = new[] { "PAST", "AMND", "BOTH", "CLAS", "ALTN", "FRGN" }
            .Select(ticker => new HolderSecurityKey(trust.Id, ticker))
            .ToArray();
        var names = await resolver.Resolve([primary, explicitPrimary, .. unproved]);

        names[primary].Name.Should().Be("Current Series");
        names[primary].IsFund.Should().BeTrue();
        names[explicitPrimary].Name.Should().Be("Current Series");
        names[explicitPrimary].IsFund.Should().BeTrue();
        foreach (var key in unproved)
        {
            names.Should().ContainKey(key);
            names[key].Name.Should().BeNull();
            names[key].IsFund.Should().BeTrue();
        }
    }

    [Fact]
    public async Task InstitutionAnswers_BatchOnlyTheDisplayedNames()
    {
        const int positions = 24;
        var first = new InstitutionalHolder { Cik = "601", Name = "First Manager" };
        var second = new InstitutionalHolder { Cik = "602", Name = "Second Manager" };
        DbContext.AddRange(first, second);
        var products = new List<EquityListing>();
        for (var index = 1; index <= positions; index++)
        {
            var ticker = $"FX{index:D2}";
            var issuer = EquityIssuerSeed.Create(
                Ticker: $"OP{index:D2}",
                Name: $"Company {index}",
                ReferenceTickers: [ticker]
            );
            products.Add(UsEquityDirectory.GetOrAddListing(issuer, ticker));
            DbContext.Add(issuer);
            foreach (var holder in new[] { first, second })
            foreach (var quarter in new[] { PriorQuarter, Quarter })
            {
                var holding = Holding(issuer, holder, quarter, ticker);
                holding.Value *= index;
                DbContext.Add(holding);
            }
        }
        await DbContext.SaveChangesAsync();

        var names = new ProductNames(
            products.ToDictionary(line => line.Id, line => $"Product {line.Ticker}")
        );
        var counter = new CommandCounter();
        await using var db = Fixture.CreateDbContext(options => options.AddInterceptors(counter));
        var tool = Sut(db, names);
        var answers = new Func<int, Task<string>>[]
        {
            limit => tool.GetInstitutionPortfolio("601", maxResults: limit),
            limit =>
                tool.GetInstitutionQuarterlyActivity("601", bucket: "increased", maxResults: limit),
            limit => tool.CompareInstitutionPortfolios("601", "602", maxResults: limit),
            limit => tool.GetInstitutionConsensusHoldings(["601", "602"], maxResults: limit),
        };

        foreach (var answer in answers)
        {
            var before = counter.Commands;
            (await answer(1)).Should().Contain("| FX24 | Product FX24 |");
            names.Requests.Should().ContainSingle().Which.Should().Equal(products[^1].Id);
            var firstPageCommands = counter.Commands - before;

            db.ChangeTracker.Clear();
            names.Requests.Clear();
            before = counter.Commands;
            var fullPage = await answer(positions);
            foreach (var product in products)
                fullPage.Should().Contain($"| {product.Ticker} | Product {product.Ticker} |");
            names
                .Requests.Should()
                .ContainSingle()
                .Which.Should()
                .BeEquivalentTo(products.Select(line => line.Id));
            (counter.Commands - before).Should().Be(firstPageCommands);

            db.ChangeTracker.Clear();
            names.Requests.Clear();
        }
    }

    private InstitutionalHoldingsTools Sut(
        EquiblesFinancialDbContext db = null,
        IListedProductNameSource productNames = null,
        IDisplayNameSource displayNameSource = null
    )
    {
        db ??= DbContext;
        return new InstitutionalHoldingsTools(
            new InstitutionalHoldingRepository(db),
            new InstitutionalHolderRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(db),
                new StockSplitRepository(db)
            ),
            ErrorManager,
            NullLogger<InstitutionalHoldingsTools>(),
            fundSeriesRepository: new FundSeriesRepository(db),
            productNameSource: productNames,
            displayNameSource: displayNameSource
        );
    }

    private static NCenRegistrantReport AnnualReport(
        EquityIssuer registrant,
        FundSeries series,
        DateOnly period,
        params string[] tickers
    )
    {
        var cik = CikNormalizer.Canonicalize(registrant.Cik);
        var accession =
            $"{cik.PadLeft(10, '0')}-25-{Interlocked.Increment(ref _annualReportSequence):D6}";
        return new NCenRegistrantReport
        {
            AccessionNumber = accession,
            RegistrantCik = cik,
            ReportEndingPeriod = period,
            FilingDate = period.AddDays(40),
            Funds =
            [
                new NCenFundReport
                {
                    FundId = $"{accession}:{series.SeriesId}",
                    SeriesId = series.SeriesId,
                    RegistrantCik = cik,
                    AccessionNumber = accession,
                    ReportEndingPeriod = period,
                    FilingDate = period.AddDays(40),
                    ExchangeListings = tickers
                        .Select(ticker => new NCenFundExchangeListing
                        {
                            Exchange = "XNMS",
                            Ticker = ticker,
                        })
                        .ToList(),
                },
            ],
        };
    }

    private static FundSeries Series(
        EquityIssuer issuer,
        string seriesId,
        string name,
        params string[] tickers
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            IdentityKey = $"cs:{issuer.Id}:{seriesId}",
            Slug = seriesId.ToLowerInvariant(),
            SeriesId = seriesId,
            SeriesName = name,
            RegistrantName = issuer.Name,
            ClassTickers = [.. tickers],
            LatestNportFilingId = Guid.NewGuid(),
        };

    // Shares grow between the quarters, so every line lands in the activity's Increased section.
    private static InstitutionalHolding Holding(
        EquityIssuer issuer,
        InstitutionalHolder holder,
        DateOnly quarter,
        string listedTicker
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InstitutionalHolderId = holder.Id,
            ListedTicker = listedTicker,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            FilingType = FilingType.Form13F,
            Shares = quarter == Quarter ? 200 : 100,
            Value = quarter == Quarter ? 2_000 : 1_000,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"{holder.Cik}-{quarter:yyyyMMdd}",
            TitleOfClass = "COM",
            Cusip = (listedTicker ?? UsEquityDirectory.MainLine(issuer).Ticker)
                .Replace("-", "")
                .PadLeft(9, '0'),
        };

    private sealed class ProductNames(IReadOnlyDictionary<Guid, string> names)
        : IListedProductNameSource
    {
        public List<Guid[]> Requests { get; } = [];

        public Task<IReadOnlyDictionary<Guid, string>> ResolveExchangeTraded(
            IReadOnlyCollection<Guid> listingIds,
            CancellationToken cancellationToken = default
        )
        {
            Requests.Add(listingIds.ToArray());
            return Task.FromResult(names);
        }
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Commands { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Commands++;
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands++;
            return ValueTask.FromResult(result);
        }
    }
}
