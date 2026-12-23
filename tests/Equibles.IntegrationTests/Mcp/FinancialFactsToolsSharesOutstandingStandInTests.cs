using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Shares outstanding a host states from its own source, on the fact tools, against Postgres. Schneider Electric's
/// reports tag no outstanding count the alias reads; its share capital notice for 31 December 2025 states 577,122,512
/// shares issued and 14,899,626 votes that cannot be cast, so 562,222,886 shares outstanding.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsSharesOutstandingStandInTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsSharesOutstandingStandInTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static readonly AnchoredStandIn Shares = AnchoredStandIns.SharesOutstanding;

    // A host's notice reader: an in-memory figure with no filing behind it.
    private sealed class NoticeSource(Guid issuerId) : IStandInFactSource
    {
        public Task<List<FinancialFact>> Read(
            AnchoredStandIn standIn,
            IReadOnlyCollection<Guid> issuerIds,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                issuerIds.Contains(issuerId) && standIn == Shares
                    ? new List<FinancialFact>
                    {
                        new()
                        {
                            EquityIssuerId = issuerId,
                            Unit = "shares",
                            PeriodType = FactPeriodType.Instant,
                            PeriodStart = new DateOnly(2025, 12, 31),
                            PeriodEnd = new DateOnly(2025, 12, 31),
                            Value = 562_222_886m,
                            FiscalYear = 2025,
                            FiscalPeriod = SecFiscalPeriod.FullYear,
                            FiledDate = new DateOnly(2026, 2, 27),
                            DimensionsKey = "",
                        },
                    }
                    : []
            );
    }

    private FinancialFactsTools Sut(Guid issuerId) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            standInSources: [new NoticeSource(issuerId)]
        );

    private async Task<EquityIssuer> Seed()
    {
        var schneider = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "SU",
            Name: "Schneider Electric",
            LegalEntityIdentifier: "969500A1YF1XUYYXS284"
        );
        DbContext.Set<EquityIssuer>().Add(schneider);
        // The alias's concept is ingested for other filers; Schneider states nothing under it.
        DbContext
            .Set<FinancialConcept>()
            .Add(
                new FinancialConcept
                {
                    Id = Guid.NewGuid(),
                    Taxonomy = FactTaxonomy.Dei,
                    Tag = "EntityCommonStockSharesOutstanding",
                    Label = "Entity Common Stock, Shares Outstanding",
                }
            );
        await DbContext.SaveChangesAsync();
        return schneider;
    }

    [Fact]
    public async Task GetFinancialFact_HostStatedCount_ReturnsItLabelled()
    {
        var schneider = await Seed();

        var result = await Sut(schneider.Id).GetFinancialFact("SU", "shares-outstanding");

        result.Should().Contain("562,222,886 " + Shares.Marker);
        result.Should().Contain(Shares.Marker + ": " + Shares.Note);
    }

    [Fact]
    public async Task CompareFinancialFact_HostStatedCount_ComparesItLabelled()
    {
        var schneider = await Seed();

        var result = await Sut(schneider.Id)
            .CompareFinancialFact(
                ["SU"],
                "shares-outstanding",
                fiscalYear: 2025,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("562,222,886");
        result.Should().Contain(Shares.Marker + ": " + Shares.Note);
    }

    // Without a host source the definition reads nothing, as before it existed.
    [Fact]
    public async Task GetFinancialFact_NoHostSource_SaysNothingIsIngested()
    {
        await Seed();
        var sut = new FinancialFactsTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );

        var result = await sut.GetFinancialFact("SU", "shares-outstanding");

        result.Should().NotContain("562,222,886");
    }
}
