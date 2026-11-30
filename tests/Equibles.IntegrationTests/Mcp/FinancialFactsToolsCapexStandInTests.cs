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
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Capital expenditures on the fact tools and the cash flow statement, against Postgres. Live repro, in EUR millions:
/// Legrand tags no property purchases line; its FY2025 report states its capex only in its own
/// <c>legrand:AcquisitionActifsImmobilises</c> (FY2025 221.1, FY2024 210.3), anchored under IFRS purchases of every
/// non-current asset and over property purchases, and the alias answered nothing for those years. Earlier years state
/// the IFRS line that includes intangibles (FY2022 177.6), which the alias answered unlabelled.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsCapexStandInTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsCapexStandInTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static readonly AnchoredStandIn Capex = AnchoredStandIns.CapitalExpenditures;

    private FinancialFactsTools FactsSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            financialConceptAnchorRepository: new FinancialConceptAnchorRepository(DbContext)
        );

    private FinancialStatementTools StatementSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            financialConceptAnchorRepository: new FinancialConceptAnchorRepository(DbContext)
        );

    private FinancialConcept Concept(string tag, FactTaxonomy taxonomy = FactTaxonomy.IfrsFull)
    {
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = taxonomy,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        return concept;
    }

    private void AddYear(
        EquityIssuer issuer,
        FinancialConcept concept,
        int fiscalYear,
        decimal millions,
        Document document = null,
        bool firstQuarter = false
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concept.Id,
                    Document = document,
                    Unit = "EUR",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(fiscalYear, 1, 1),
                    PeriodEnd = firstQuarter
                        ? new DateOnly(fiscalYear, 3, 31)
                        : new DateOnly(fiscalYear, 12, 31),
                    Value = millions * 1_000_000m,
                    FiscalYear = fiscalYear,
                    FiscalPeriod = firstQuarter ? SecFiscalPeriod.Q1 : SecFiscalPeriod.FullYear,
                    Form = DocumentType.EsefAnnualReport,
                    FiledDate = new DateOnly(fiscalYear + 1, 4, 9),
                    AccessionNumber = document?.AccessionNumber ?? $"esef-legrand-{fiscalYear}-fr",
                    DimensionsKey = "",
                }
            );

    private Document Report(EquityIssuer issuer, int fiscalYear)
    {
        var report = new Document
        {
            Issuer = issuer,
            Content = new File
            {
                Name = "primary-doc",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingDate = new DateOnly(fiscalYear + 1, 4, 9),
            ReportingForDate = new DateOnly(fiscalYear, 12, 31),
            AccessionNumber = $"esef-legrand-{fiscalYear}-fr",
        };
        DbContext.Add(report);
        return report;
    }

    private void Anchor(
        Document report,
        FinancialConcept own,
        FinancialConcept ifrs,
        bool ifrsIsWider
    ) =>
        DbContext.Add(
            new FinancialConceptAnchor
            {
                Document = report,
                FinancialConceptId = own.Id,
                IfrsConceptId = ifrs.Id,
                IfrsIsWider = ifrsIsWider,
            }
        );

    private async Task Seed(bool anchored = true, bool olderReportAnchored = false)
    {
        var legrand = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "LR",
            Name: "Legrand",
            LegalEntityIdentifier: "969500XXRPGD7HCAFA90"
        );
        DbContext.Set<EquityIssuer>().Add(legrand);
        var report = Report(legrand, 2025);
        var olderReport = Report(legrand, 2024);
        var combined = Concept(Capex.WiderIfrsTag);
        var propertyPurchases = Concept(Capex.NarrowerIfrsTag);
        var own = Concept("legrand:AcquisitionActifsImmobilises", FactTaxonomy.Custom);
        AddYear(legrand, combined, 2022, 177.6m);
        AddYear(legrand, combined, 2022, 41.2m, firstQuarter: true);
        AddYear(legrand, own, 2025, 221.1m, report);
        AddYear(legrand, own, 2024, 210.3m, report);
        AddYear(legrand, own, 2024, 210.3m, olderReport);
        var operatingCashFlow = Concept("CashFlowsFromUsedInOperatingActivities");
        AddYear(legrand, operatingCashFlow, 2025, 1_900m, report);
        AddYear(legrand, operatingCashFlow, 2024, 1_800m, report);
        AddYear(legrand, operatingCashFlow, 2022, 1_500m);
        AddYear(legrand, operatingCashFlow, 2022, 300m, firstQuarter: true);
        if (anchored)
        {
            Anchor(report, own, combined, ifrsIsWider: true);
            Anchor(report, own, propertyPurchases, ifrsIsWider: false);
        }
        if (olderReportAnchored)
        {
            Anchor(olderReport, own, combined, ifrsIsWider: true);
            Anchor(olderReport, own, propertyPurchases, ifrsIsWider: false);
        }
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetFinancialFact_AnchoredOwnLine_ReturnsItLabelledBesideTheCombinedLine()
    {
        await Seed();

        var result = await FactsSut().GetFinancialFact("LR", "capital-expenditures");

        result.Should().Contain("221,100,000 " + Capex.Marker);
        result.Should().Contain("210,300,000 " + Capex.Marker);
        result.Should().Contain("177,600,000 " + Capex.Marker);
        result.Should().Contain(Capex.Marker + ": " + Capex.Note);
    }

    // A company line no report anchors stays out: its name alone proves nothing.
    [Fact]
    public async Task GetFinancialFact_UnanchoredOwnLine_StaysOut()
    {
        await Seed(anchored: false);

        var result = await FactsSut().GetFinancialFact("LR", "capital-expenditures");

        result.Should().NotContain("221,100,000");
        result.Should().Contain("177,600,000 " + Capex.Marker);
    }

    [Fact]
    public async Task CompareFinancialFact_AnchoredOwnLine_ComparesItLabelled()
    {
        await Seed();

        var result = await FactsSut()
            .CompareFinancialFact(
                ["LR"],
                "capital-expenditures",
                fiscalYear: 2025,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("221,100,000");
        result.Should().Contain(Capex.Marker + ": " + Capex.Note);
    }

    [Fact]
    public async Task GetFinancialStatement_AnchoredOwnLine_CashFlowLineSaysItIncludesIntangibles()
    {
        await Seed();

        var result = await StatementSut()
            .GetFinancialStatement("LR", statement: "cashflow", year: 2025, period: "FY");

        result.Should().Contain("| Includes intangibles |");
        result.Should().Contain(Capex.Note);
    }

    // Both reports anchor the line and state FY2024: the statement reads one figure, as it reads any concept a
    // later report states again.
    [Fact]
    public async Task GetFinancialStatement_TwoAnchoredReportsStateOneYear_ShowsOneLabelledFigure()
    {
        await Seed(olderReportAnchored: true);

        var result = await StatementSut()
            .GetFinancialStatement("LR", statement: "cashflow", year: 2024, period: "FY");

        result.Should().Contain("210,300,000");
        result.Split('\n').Count(line => line.Contains("| Includes intangibles |")).Should().Be(1);
    }

    // The IFRS line states a quarter and the year; a quarter asked for reads the quarter, labelled.
    [Fact]
    public async Task GetFinancialStatement_CombinedLineQuarter_ReadsTheQuarterLabelled()
    {
        await Seed();

        var result = await StatementSut()
            .GetFinancialStatement("LR", statement: "cashflow", year: 2022, period: "Q1");

        result.Should().Contain("41,200,000");
        result.Should().NotContain("177,600,000");
        result.Should().Contain("| Includes intangibles |");
    }
}
