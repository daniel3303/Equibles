using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// GetFinancialFact reads the annual figures a host states (<see cref="IAnnualFinancialFactsReader"/>) in place of
/// the facts' annual rows: stated years replace and add, a year left out or an empty history is withheld, quarters
/// stay the facts'. Made-up issuer: revenue of 80M, 100M and 120M for 2023 to 2025, and 2025 quarters of 25M, 32M and
/// 35M, so the facts work out a fourth quarter of 28M.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class FinancialFactsToolsAnnualFactsReaderTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsAnnualFactsReaderTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialFactsTools Sut(IAnnualFinancialFactsReader reader = null) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            documentRepository: new DocumentRepository(DbContext),
            annualFactsReader: reader
        );

    private FinancialConcept AddConcept(string tag)
    {
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        return concept;
    }

    private void AddFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int year,
        SecFiscalPeriod period,
        DateOnly start,
        DateOnly end,
        decimal value,
        string unit = "USD"
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = value,
                    FiscalYear = year,
                    FiscalPeriod = period,
                    Form =
                        period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate = end.AddDays(40),
                    AccessionNumber = $"0000000001-{year % 100:00}-{(int)period:000}{end.Month:00}",
                }
            );

    private void AddYear(EquityIssuer stock, FinancialConcept concept, int year, decimal value) =>
        AddFact(
            stock,
            concept,
            year,
            SecFiscalPeriod.FullYear,
            new DateOnly(year, 1, 1),
            new DateOnly(year, 12, 31),
            value
        );

    private async Task<EquityIssuer> Seed()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ACME",
            Name: "Acme Corp",
            Cik: "0000000001"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenue = AddConcept("Revenues");
        AddYear(stock, revenue, 2023, 80_000_000m);
        AddYear(stock, revenue, 2024, 100_000_000m);
        AddYear(stock, revenue, 2025, 120_000_000m);
        AddFact(
            stock,
            revenue,
            2025,
            SecFiscalPeriod.Q1,
            new(2025, 1, 1),
            new(2025, 3, 31),
            25_000_000m
        );
        AddFact(
            stock,
            revenue,
            2025,
            SecFiscalPeriod.Q2,
            new(2025, 4, 1),
            new(2025, 6, 30),
            32_000_000m
        );
        AddFact(
            stock,
            revenue,
            2025,
            SecFiscalPeriod.Q3,
            new(2025, 7, 1),
            new(2025, 9, 30),
            35_000_000m
        );
        await DbContext.SaveChangesAsync();
        return stock;
    }

    [Fact]
    public async Task GetFinancialFact_NoReaderOrUnhandled_AnswersTheSame()
    {
        var stock = await Seed();
        var otherMetric = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.NetIncome,
            FakeAnnualFactsReader.Figure(2025, 1m)
        );

        var standalone = await Sut().GetFinancialFact("ACME", "revenue");

        (await Sut(new FakeAnnualFactsReader()).GetFinancialFact("ACME", "revenue"))
            .Should()
            .Be(standalone);
        (await Sut(otherMetric).GetFinancialFact("ACME", "revenue")).Should().Be(standalone);
        standalone.Should().Contain("$120,000,000").And.Contain("$28,000,000 (derived)");
    }

    [Fact]
    public async Task GetFinancialFact_StatedYears_ReplaceWithholdAndAdd_QuartersStayTheFacts()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m),
            FakeAnnualFactsReader.Figure(2024, 100_000_000m),
            FakeAnnualFactsReader.Figure(2022, 60_000_000m)
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue");

        result.Should().Contain("$110,000,000").And.NotContain("$120,000,000");
        result.Should().Contain("$60,000,000", "a year the facts lack is added");
        result.Should().NotContain("$80,000,000", "2023 is withheld");
        result
            .Should()
            .Contain("$28,000,000 (derived)", "quarters are worked out from the facts first");
        var capture = scope.Get<FinancialFactHistoryCapture>();
        capture
            .Rows.Where(row => row.Period == SecFiscalPeriod.FullYear)
            .Select(row => (row.FiscalYear, row.Value))
            .Should()
            .Equal((2025, 110_000_000m), (2024, 100_000_000m), (2022, 60_000_000m));
        capture.TotalPeriods.Should().Be(7);
        reader.Reads.Should().Be(1);
    }

    [Fact]
    public async Task GetFinancialFact_EmptyHistory_WithholdsEveryYearAndKeepsTheQuarters()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(stock.Id, AnnualFactsMetric.Revenue);

        var all = await Sut(reader).GetFinancialFact("ACME", "revenue");
        var years = await Sut(reader).GetFinancialFact("ACME", "revenue", fiscalPeriod: "FY");

        all.Should().Contain("$25,000,000").And.Contain("$28,000,000 (derived)");
        all.Should().NotContain("$120,000,000").And.NotContain("$100,000,000");
        years.Should().StartWith("No 'revenue' data found for ACME with the given filters.");
        years.Should().Contain("Rows on record for 'revenue'").And.Contain("fiscal periods Q1");
    }

    [Fact]
    public async Task GetFinancialFact_Synonym_ReadsTheStatedFigures()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m)
        );

        var result = await Sut(reader).GetFinancialFact("ACME", "sales", fiscalPeriod: "FY");

        result.Should().Contain("$110,000,000").And.NotContain("$120,000,000");
    }

    [Fact]
    public async Task GetFinancialFact_AliasWithNoIngestedConcept_ShowsTheStatedFigures()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.DilutedEps,
            FakeAnnualFactsReader.Figure(2025, 2.5m, "USD/shares", FactSplitKind.PerShare)
        );

        var standalone = await Sut().GetFinancialFact("ACME", "eps-diluted");
        var result = await Sut(reader).GetFinancialFact("ACME", "eps-diluted");

        standalone.Should().StartWith("No 'eps-diluted' data has been ingested");
        result.Should().Contain("| 2025-01-01 | 2025-12-31 | 2025 | FY | $2.50 | USD/shares |");
    }

    [Fact]
    public async Task GetFinancialFact_DateLimits_ApplyToTheStatedYears()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m),
            FakeAnnualFactsReader.Figure(2024, 99_000_000m)
        );

        var result = await Sut(reader)
            .GetFinancialFact("ACME", "revenue", fromDate: "2024-01-01", toDate: "2024-12-31");

        result.Should().Contain("$99,000,000").And.NotContain("$110,000,000");
    }

    [Fact]
    public async Task GetFinancialFact_ResultCap_CountsTheStatedHistory()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m)
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue", maxResults: 3);

        result.Should().Contain("_Showing first 3 of 5 results");
        var capture = scope.Get<FinancialFactHistoryCapture>();
        capture.Rows.Should().HaveCount(3);
        capture.TotalPeriods.Should().Be(5, "four quarters and the one stated year");
    }

    [Fact]
    public async Task GetFinancialFact_OriginallyReportedOrFormFiltered_KeepsTheFiledYears()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(stock.Id, AnnualFactsMetric.Revenue);

        (await Sut(reader).GetFinancialFact("ACME", "revenue", asOriginallyReported: true))
            .Should()
            .Contain("$120,000,000");
        (await Sut(reader).GetFinancialFact("ACME", "revenue", form: "10-K"))
            .Should()
            .Contain("$120,000,000");
        reader.Reads.Should().Be(0);
    }

    [Fact]
    public async Task GetFinancialFact_StatedPerShareFigure_IsRestatedAcrossALaterSplit()
    {
        var stock = await Seed();
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = stock.Presentation.EquityListingId,
                    PriceSeriesTicker = stock.Presentation.Listing.Ticker,
                    EffectiveDate = new DateOnly(2026, 6, 1),
                    Numerator = 4m,
                    Denominator = 1m,
                }
            );
        await DbContext.SaveChangesAsync();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.DilutedEps,
            FakeAnnualFactsReader.Figure(2025, 8m, "USD/shares", FactSplitKind.PerShare)
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "eps-diluted");

        result.Should().Contain("| $2.00 | USD/shares |").And.Contain("split-adjusted");
        scope.Get<FinancialFactHistoryCapture>().Rows.Single().Value.Should().Be(2m);
    }

    [Fact]
    public async Task GetFinancialFact_FigureWithoutAFiling_LeavesItsCellsEmpty()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m)
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue", fiscalPeriod: "FY");

        result
            .Should()
            .Contain(
                "| 2025-01-01 | 2025-12-31 | 2025 | FY | $110,000,000 | USD |  | 2026-02-15 |  |"
            );
        result.Should().NotContain("documentId");
        var row = scope.Get<FinancialFactHistoryCapture>().Rows.Single();
        row.Form.Should().BeNull();
        row.DocumentId.Should().BeNull();
    }

    [Fact]
    public async Task GetFinancialFact_FigureWithItsFiling_PointsAtTheDocument()
    {
        var stock = await Seed();
        var filing = FactDocumentSeed.Filing(stock, DocumentType.TenK, "Revenue 110 million");
        DbContext.Set<Document>().Add(filing);
        await DbContext.SaveChangesAsync();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m) with
            {
                Form = DocumentType.TenK,
                AccessionNumber = "0000000001-26-000009",
                DocumentId = filing.Id,
            }
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue", fiscalPeriod: "FY");

        result.Should().Contain($"| 10-K | 2026-02-15 | 0000000001-26-000009 | {filing.Id} |");
        scope.Get<FinancialFactHistoryCapture>().Rows.Single().DocumentId.Should().Be(filing.Id);
    }

    [Fact]
    public async Task GetFinancialFact_SignCorrectedNetIncome_CarriesTheSignNote()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.NetIncome,
            FakeAnnualFactsReader.Figure(2025, -7_000_000m) with
            {
                Flags = AnnualFactFlags.SignCorrected,
            }
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "net-income");

        result.Should().Contain("7,000,000");
        scope
            .Get<FinancialFactHistoryCapture>()
            .Notes.Should()
            .Contain("Net income takes the sign the filing's own totals prove.");
    }

    // A filer whose stored 2025 revenue of 100M and quarters of 20M each work out a fourth quarter of 40M.
    private async Task<EquityIssuer> SeedEvenQuarters()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "EVEN",
            Name: "Even Quarters Inc",
            Cik: "0000000002"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenue = AddConcept("Revenues");
        AddYear(stock, revenue, 2025, 100_000_000m);
        foreach (
            var (period, quarter) in new[]
            {
                (SecFiscalPeriod.Q1, 1),
                (SecFiscalPeriod.Q2, 2),
                (SecFiscalPeriod.Q3, 3),
            }
        )
        {
            var start = new DateOnly(2025, quarter * 3 - 2, 1);
            AddFact(
                stock,
                revenue,
                2025,
                period,
                start,
                start.AddMonths(3).AddDays(-1),
                20_000_000m
            );
        }
        await DbContext.SaveChangesAsync();
        return stock;
    }

    private const string QuarterFromTheYearShown =
        "a fourth as the year row less the three quarter rows shown";
    private const string QuarterFromTheFiledYear =
        "a fourth as the filed annual figure less the three filed quarters. The annual figures shown are not always "
        + "the filed ones, so a derived quarter may not add up to the year shown.";
    private const string QuarterFromTheFiledYearCard =
        "A quarter with no form is worked out from its fiscal year's filed figures and may not add up to the year shown.";

    [Fact]
    public async Task GetFinancialFact_StatedOrWithheldYear_SaysTheDerivedQuarterComesFromTheFiledYear()
    {
        // Filed 100M less 20M three times is 40M, shown beside a stated 120M year it does not add up to.
        var stock = await SeedEvenQuarters();
        var stated = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 120_000_000m)
        );
        var withheld = new FakeAnnualFactsReader().States(stock.Id, AnnualFactsMetric.Revenue);

        var standalone = await Sut().GetFinancialFact("EVEN", "revenue");
        using var scope = McpResultCapture.Begin();
        var statedAnswer = await Sut(stated).GetFinancialFact("EVEN", "revenue");
        var statedNotes = scope.Get<FinancialFactHistoryCapture>().Notes;
        var withheldAnswer = await Sut(withheld).GetFinancialFact("EVEN", "revenue");

        standalone
            .Should()
            .Contain(QuarterFromTheYearShown)
            .And.NotContain(QuarterFromTheFiledYear);
        statedAnswer.Should().Contain("$40,000,000 (derived)").And.Contain("$120,000,000");
        statedAnswer
            .Should()
            .Contain(QuarterFromTheFiledYear)
            .And.NotContain(QuarterFromTheYearShown);
        statedNotes.Should().Contain(QuarterFromTheFiledYearCard);
        withheldAnswer
            .Should()
            .Contain("$40,000,000 (derived)")
            .And.Contain(QuarterFromTheFiledYear);
    }

    [Fact]
    public async Task GetFinancialFact_FigureNamingNoFilingDate_LeavesTheFiledCellEmpty()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m) with
            {
                FiledDate = null,
            }
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue", fiscalPeriod: "FY");

        result
            .Should()
            .Contain("| 2025-01-01 | 2025-12-31 | 2025 | FY | $110,000,000 | USD |  |  |  |");
        result.Should().NotContain("0001-01-01");
        scope.Get<FinancialFactHistoryCapture>().Rows.Single().Filed.Should().BeNull();
    }

    [Fact]
    public async Task CompareFinancialFact_FigureNamingNoFilingDate_LeavesTheFiledCellEmpty()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m) with
            {
                FiledDate = null,
            }
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader)
            .CompareFinancialFact(["ACME"], "revenue", fiscalYear: 2025, fiscalPeriod: "FY");

        result.Should().Contain("| $110,000,000 | USD | 2025-12-31 |  |  |");
        result.Should().NotContain("0001-01-01");
        scope.Get<FinancialFactComparisonCapture>().Rows.Single().Fact.Filed.Should().BeNull();
    }

    [Fact]
    public async Task GetFinancialFact_StatedYearsAsStored_CappedAnswerIsTheFactsAnswer()
    {
        // The 2025 year and its derived fourth quarter both end on 31 December; a host stating every year exactly as
        // stored must leave which of them a one-row answer shows as it was.
        var stock = await Seed();
        var stored = await DbContext
            .Set<FinancialFact>()
            .Where(f => f.EquityIssuerId == stock.Id && f.FiscalPeriod == SecFiscalPeriod.FullYear)
            .ToListAsync();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            [
                .. stored
                    .OrderByDescending(f => f.PeriodEnd)
                    .Select(f => new AnnualFact
                    {
                        FiscalYear = f.FiscalYear,
                        PeriodStart = f.PeriodStart,
                        PeriodEnd = f.PeriodEnd,
                        Unit = f.Unit,
                        FiledValue = f.Value,
                        FiledDate = f.FiledDate,
                        ShareBasisDate = f.FiledDate,
                        SplitKind = FactSplitKind.None,
                        Form = f.Form,
                        AccessionNumber = f.AccessionNumber,
                        FinancialConceptId = f.FinancialConceptId,
                    }),
            ]
        );

        // One row is the year alone; more rows show the derived quarter, whose note then says it comes from the
        // filed year, so those answers are compared up to that note.
        (await Sut(reader).GetFinancialFact("ACME", "revenue", maxResults: 1))
            .Should()
            .Be(await Sut().GetFinancialFact("ACME", "revenue", maxResults: 1));
        foreach (var cap in new[] { 2, 50 })
            Rows(await Sut(reader).GetFinancialFact("ACME", "revenue", maxResults: cap))
                .Should()
                .Be(
                    Rows(await Sut().GetFinancialFact("ACME", "revenue", maxResults: cap)),
                    $"capped at {cap}"
                );

        static string Rows(string answer) => answer[..answer.IndexOf("\n_(derived)")];
    }
}
