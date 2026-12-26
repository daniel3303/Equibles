using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Mcp.Contracts;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class DirectFinancialFactTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private FinancialFactsTools Tools(IDirectFinancialFact direct = null) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            direct: direct
        );

    [Fact]
    public async Task History_PassesValidatedFiltersOnlyForAnExplicitHostKey()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ACME",
            Name: "Acme",
            Cik: "0000000001"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        await DbContext.SaveChangesAsync();
        var tools = Tools(new Observation());
        Assert.Contains("Unknown concept", await Tools().GetFinancialFact("ACME", "example"));
        Assert.Contains("example", await tools.GetFinancialFact("ACME", "unknown"));
        var bad = await tools.GetFinancialFact("ACME", "example", fromDate: "bad");
        Assert.Contains("Unknown date", bad);
        Assert.Equal(
            "Acme 10-Q 2025-01-01 2025-09-30 Q2 200 True",
            await tools.GetFinancialFact(
                "ACME",
                "EXAMPLE",
                "10-Q",
                "2025-01-01",
                "2025-09-30",
                500,
                true,
                "Q2"
            )
        );
        var ordinary = await tools.GetFinancialFact("ACME", "shares-outstanding", "10-Q");
        Assert.DoesNotContain("Acme 10-Q", ordinary);
    }

    [Fact]
    public async Task Comparison_ValidatesPeriodAndTickersBeforeDelegating()
    {
        var tools = Tools(new Observation());
        Assert.Contains("example", await tools.CompareFinancialFact(["ABC"], "unknown", 2025));
        var bad = await tools.CompareFinancialFact(["ABC"], "example", 2025, "ZZ");
        Assert.Contains("Unknown period", bad);
        Assert.Equal(
            "ABC,XYZ 2025 FullYear True",
            await tools.CompareFinancialFact(["ABC", "XYZ"], "example", 2025, basis: "calendar")
        );
    }

    private sealed class Observation : IDirectFinancialFact
    {
        public string Key => "example";

        public Task<string> History(
            EquityIssuer issuer,
            DocumentType form,
            DateOnly? from,
            DateOnly? to,
            SecFiscalPeriod? period,
            int limit,
            bool original
        ) =>
            Task.FromResult(
                $"{issuer.Name} {form.DisplayName} {from:yyyy-MM-dd} {to:yyyy-MM-dd} {period} {limit} {original}"
            );

        public Task<string> Compare(
            IReadOnlyList<string> tickers,
            int year,
            SecFiscalPeriod period,
            bool calendar
        ) => Task.FromResult($"{string.Join(",", tickers)} {year} {period} {calendar}");
    }
}
