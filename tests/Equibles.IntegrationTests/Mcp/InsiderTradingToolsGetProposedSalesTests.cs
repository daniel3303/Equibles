using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Tools;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp.Contracts;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class InsiderTradingToolsGetForm144ProposedSalesTests : ParadeDbMcpTestBase
{
    public InsiderTradingToolsGetForm144ProposedSalesTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private InsiderTradingTools Sut(IDisplayNameSource displayNameSource = null) =>
        new(
            new InsiderTransactionRepository(DbContext),
            new InsiderOwnerRepository(DbContext),
            new Form144FilingRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<InsiderTradingTools>(),
            displayNameSource: displayNameSource
        );

    // GetForm144ProposedSales had no happy-path coverage — only the skipped negative-maxResults
    // repro (GH-2980) referenced it. Pin that a seeded Form 144 renders into the table with
    // the seller, share count, aggregate market value, approximate sale date, and broker so
    // the success path is guarded against regression (e.g. a dropped or reordered column).
    [Fact]
    public async Task GetForm144ProposedSales_SameCikRequiresVerificationOfEachSellerLabel()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ACME",
            Name: "ACME INC",
            Cik: "0000000320"
        );
        var owner = new InsiderOwner { OwnerCik = "0001234567", Name = "ARDEN, A" };
        DbContext.AddRange(stock, owner);
        DbContext.AddRange(
            Notice(20, owner.OwnerCik, "ARDEN A", "100"),
            Notice(19, owner.OwnerCik, "ARDEN FAMILY TRUST", "101"),
            Notice(18, null, "UNIDENTIFIED SELLER", "102"),
            Notice(17, owner.OwnerCik, "OLDER SELLER", "103")
        );
        await DbContext.SaveChangesAsync();

        var company = new DisplayNameRequest.Company(stock.Id, stock.Name);
        var person = new DisplayNameRequest.InsiderOwner(owner.OwnerCik, owner.Name, "ARDEN A");
        var trust = person with { SellerLabel = "ARDEN FAMILY TRUST" };
        var source = Substitute.For<IDisplayNameSource>();
        source
            .Resolve(
                Arg.Any<IReadOnlyCollection<DisplayNameRequest>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<DisplayNameRequest, string>
                {
                    [company] = "Acme",
                    [person] = "Avery Arden",
                    [person with { SellerLabel = null }] = "Wrong owner fallback",
                    [trust with { FiledName = "PREVIOUS OWNER" }] = "Stale name",
                    [trust with { SellerLabel = "Arden Family Trust" }] = "Wrong seller label",
                }
            );

        var result = await Sut(source).GetForm144ProposedSales("ACME", maxResults: 3);

        result
            .Should()
            .Contain("Recent proposed sales (Form 144) for Acme (ACME)")
            .And.Contain("| Avery Arden (filed as ARDEN A) | Director | 10 | $500 |")
            .And.Contain("| ARDEN FAMILY TRUST |")
            .And.Contain("| UNIDENTIFIED SELLER |")
            .And.Contain("| FILED REMARK |")
            .And.NotContain("OLDER SELLER");
        await source
            .Received(1)
            .Resolve(
                Arg.Is<IReadOnlyCollection<DisplayNameRequest>>(items =>
                    items.Count == 3
                    && items.Contains(company)
                    && items.Contains(person)
                    && items.Contains(trust)
                ),
                Arg.Any<CancellationToken>()
            );
        source.ReceivedCalls().Should().ContainSingle();

        Form144Filing Notice(int day, string cik, string seller, string accession) =>
            new()
            {
                EquityIssuerId = stock.Id,
                AccessionNumber = accession,
                FilingDate = new DateOnly(2026, 4, day),
                FilerCik = cik,
                SellerName = seller,
                RelationshipToIssuer = "Director",
                SharesToBeSold = 10,
                AggregateMarketValue = 500,
                Remarks = "FILED REMARK",
            };
    }

    [Fact]
    public async Task GetForm144ProposedSales_StockWithFiling_RendersForm144Row()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<Form144Filing>()
            .Add(
                new Form144Filing
                {
                    EquityIssuerId = stock.Id,
                    AccessionNumber = "0000320193-26-000001",
                    FilingDate = new DateOnly(2026, 4, 20),
                    SellerName = "Jane Insider",
                    RelationshipToIssuer = "Director",
                    SecurityClassTitle = "Common Stock",
                    BrokerName = "Goldman Sachs",
                    SharesToBeSold = 500_000,
                    AggregateMarketValue = 87_500_000,
                    SharesOutstanding = 16_000_000_000,
                    ApproxSaleDate = new DateOnly(2026, 5, 1),
                    SecuritiesExchangeName = "NASDAQ",
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetForm144ProposedSales("AAPL");

        result.Should().Contain("Jane Insider");
        result.Should().Contain("| Director |");
        result.Should().Contain("| 500,000 |");
        result.Should().Contain("| $87,500,000 |");
        result.Should().Contain("| 2026-05-01 |");
        result.Should().Contain("| Goldman Sachs |");
    }
}
