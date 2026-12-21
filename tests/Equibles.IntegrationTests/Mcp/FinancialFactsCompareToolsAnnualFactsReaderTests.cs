using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// CompareFinancialFact compares the fiscal year a host states for an issuer (<see cref="IAnnualFinancialFactsReader"/>)
/// as GetFinancialFact shows it: a stated figure replaces the pick, a withheld year leaves the issuer without a row
/// and never the facts' figure, and a calendar comparison places a stated year by its own dates. Made-up issuers: ACME
/// (December year end) with 2025 revenue of 120M, BETA with 300M, and JANCO (January year end) with 500M for the
/// year ended January 2026, stored as fiscal 2026.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class FinancialFactsCompareToolsAnnualFactsReaderTests : ParadeDbMcpTestBase
{
    public FinancialFactsCompareToolsAnnualFactsReaderTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialFactsTools Sut(IAnnualFinancialFactsReader reader = null) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            annualFactsReader: reader
        );

    private FinancialFactComparisonReader Reader(IAnnualFinancialFactsReader reader) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            annualFactsReader: reader
        );

    private EquityIssuer AddStock(string ticker, string cik)
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Inc.",
            Cik: cik
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        return stock;
    }

    private void AddFact(
        EquityIssuer stock,
        Guid conceptId,
        int year,
        SecFiscalPeriod period,
        DateOnly start,
        DateOnly end,
        decimal value
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = conceptId,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = value,
                    FiscalYear = year,
                    FiscalPeriod = period,
                    Form =
                        period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate = end.AddDays(40),
                    AccessionNumber = $"{stock.Id:N}"[..10] + $"-{year % 100:00}-{(int)period:000}",
                }
            );

    private async Task<(EquityIssuer Acme, EquityIssuer Beta, EquityIssuer Janco)> Seed()
    {
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        DbContext.Set<FinancialConcept>().Add(revenue);
        var acme = AddStock("ACME", "0000000001");
        var beta = AddStock("BETA", "0000000002");
        var janco = AddStock("JANCO", "0000000003");
        AddFact(
            acme,
            revenue.Id,
            2025,
            SecFiscalPeriod.FullYear,
            new(2025, 1, 1),
            new(2025, 12, 31),
            120_000_000m
        );
        AddFact(
            acme,
            revenue.Id,
            2025,
            SecFiscalPeriod.Q1,
            new(2025, 1, 1),
            new(2025, 3, 31),
            25_000_000m
        );
        AddFact(
            beta,
            revenue.Id,
            2025,
            SecFiscalPeriod.FullYear,
            new(2025, 1, 1),
            new(2025, 12, 31),
            300_000_000m
        );
        AddFact(
            janco,
            revenue.Id,
            2026,
            SecFiscalPeriod.FullYear,
            new(2025, 2, 1),
            new(2026, 1, 31),
            500_000_000m
        );
        await DbContext.SaveChangesAsync();
        return (acme, beta, janco);
    }

    [Fact]
    public async Task CompareFinancialFact_NoReaderOrUnhandled_AnswersTheSame()
    {
        await Seed();

        var standalone = await Sut().CompareFinancialFact(["ACME", "BETA"], "revenue", 2025);

        (
            await Sut(new FakeAnnualFactsReader())
                .CompareFinancialFact(["ACME", "BETA"], "revenue", 2025)
        )
            .Should()
            .Be(standalone);
        standalone.Should().Contain("$120,000,000").And.Contain("$300,000,000");
    }

    [Fact]
    public async Task CompareFinancialFact_StatedAndWithheld_ReplacesOneAndSkipsTheOther()
    {
        var (acme, beta, _) = await Seed();
        var reader = new FakeAnnualFactsReader()
            .States(
                acme.Id,
                AnnualFactsMetric.Revenue,
                FakeAnnualFactsReader.Figure(2025, 110_000_000m)
            )
            .States(beta.Id, AnnualFactsMetric.Revenue);

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).CompareFinancialFact(["ACME", "BETA"], "revenue", 2025);

        result.Should().Contain("| ACME | ACME Inc. | $110,000,000 |");
        result.Should().NotContain("$120,000,000").And.NotContain("$300,000,000");
        result.Should().Contain("Skipped: BETA (no data).");
        var capture = scope.Get<FinancialFactComparisonCapture>();
        capture.Rows.Should().ContainSingle().Which.Fact.Value.Should().Be(110_000_000m);
        reader.Reads.Should().Be(2);
    }

    [Fact]
    public async Task CompareFinancialFact_IssuerTheFactsLack_IsAddedFromItsStatedYear()
    {
        await Seed();
        var newco = AddStock("NEWCO", "0000000004");
        await DbContext.SaveChangesAsync();
        var reader = new FakeAnnualFactsReader().States(
            newco.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 42_000_000m)
        );

        var result = await Sut(reader).CompareFinancialFact(["ACME", "NEWCO"], "revenue", 2025);

        result.Should().Contain("$42,000,000").And.Contain("$120,000,000");
        result.Should().NotContain("Skipped");
    }

    [Fact]
    public async Task CompareFinancialFact_PartYear_IsNeverCompared()
    {
        var (acme, _, _) = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            acme.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 40_000_000m) with
            {
                PeriodStart = new DateOnly(2025, 7, 1),
                IsComparable = false,
            }
        );

        var result = await Sut(reader).CompareFinancialFact(["ACME", "BETA"], "revenue", 2025);

        result.Should().Contain("Skipped: ACME (no data).").And.NotContain("$40,000,000");
    }

    [Fact]
    public async Task CompareFinancialFact_Quarter_StaysTheFacts()
    {
        var (acme, _, _) = await Seed();
        var reader = new FakeAnnualFactsReader().States(acme.Id, AnnualFactsMetric.Revenue);

        var result = await Sut(reader)
            .CompareFinancialFact(["ACME"], "revenue", 2025, fiscalPeriod: "Q1");

        result.Should().Contain("$25,000,000");
        reader.Reads.Should().Be(0);
    }

    [Fact]
    public async Task CompareFinancialFact_Calendar_PlacesAStatedJanuaryYearByItsDates()
    {
        var (acme, _, janco) = await Seed();
        var reader = new FakeAnnualFactsReader()
            .States(
                janco.Id,
                AnnualFactsMetric.Revenue,
                FakeAnnualFactsReader.Figure(2026, 480_000_000m) with
                {
                    PeriodStart = new DateOnly(2025, 2, 1),
                    PeriodEnd = new DateOnly(2026, 1, 31),
                }
            )
            .States(acme.Id, AnnualFactsMetric.Revenue, FakeAnnualFactsReader.Figure(2026, 1m));

        var result = await Sut(reader)
            .CompareFinancialFact(["ACME", "JANCO"], "revenue", 2025, basis: "calendar");

        result.Should().Contain("$480,000,000").And.NotContain("$500,000,000");
        result
            .Should()
            .Contain(
                "Skipped: ACME (no data).",
                "ACME's calendar 2025 is withheld, 2026 never stands in"
            );
    }

    [Fact]
    public async Task Compare_ConceptNeverIngested_StillComparesStatedFigures()
    {
        var (acme, _, _) = await Seed();
        FinancialConceptAliases.TryResolve("eps-diluted", out var eps);
        var reader = new FakeAnnualFactsReader().States(
            acme.Id,
            AnnualFactsMetric.DilutedEps,
            FakeAnnualFactsReader.Figure(2025, 2.5m, "USD/shares", FactSplitKind.PerShare)
        );

        (await Reader(null).Compare(eps, [acme], 2025, SecFiscalPeriod.FullYear, false))
            .Should()
            .BeNull();
        var comparison = await Reader(reader)
            .Compare(eps, [acme], 2025, SecFiscalPeriod.FullYear, false);

        comparison.BestByIssuer[acme.Id].Value.Should().Be(2.5m);
        comparison
            .SplitKindOf(comparison.BestByIssuer[acme.Id])
            .Should()
            .Be(FactSplitKind.PerShare);
    }
}
