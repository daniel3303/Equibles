using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The lines a cash-flow statement presents under tags the aliases do not read, on the fact tools and the statement,
/// against Postgres, in USD millions: FIX's FY2025 10-K tags its depreciation (62.4) as the total beside 79.58 of
/// amortization, and Gartner tags its additions to property (115.142) as payments for capital improvements. The
/// statements are the filings' own, recorded from production.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsPresentedCashFlowTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsPresentedCashFlowTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static readonly DateOnly YearStart = new(2025, 1, 1);
    private static readonly DateOnly YearEnd = new(2025, 12, 31);
    private static readonly DateOnly Filed = new(2026, 2, 19);

    // A host with the anchor tables, and one with the calculation arcs too, reads the depreciation sums another way
    // (DepreciationTotalFacts.LoadReportedSums).
    private FinancialFactsTools FactsSut(bool anchors = false, bool calculations = false) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            financialConceptAnchorRepository: anchors
                ? new FinancialConceptAnchorRepository(DbContext)
                : null,
            financialConceptCalculationRepository: calculations
                ? new FinancialConceptCalculationRepository(DbContext)
                : null
        );

    private FinancialStatementTools StatementSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

    private async Task<Guid> Seed(
        string ticker,
        string accession,
        string statement,
        params (string Tag, decimal Millions)[] figures
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes("10-K") };
        var report = new Document
        {
            Issuer = issuer,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
                Size = content.Bytes.Length,
                FileContent = content,
            },
            DocumentType = DocumentType.TenK,
            AccessionNumber = accession,
            ReportingDate = Filed,
            ReportingForDate = YearEnd,
            LineCount = 1,
        };
        DbContext.Set<Document>().Add(report);
        DbContext
            .Set<ReportedFinancialStatement>()
            .Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer.Id,
                    Document = report,
                    AccessionNumber = accession,
                    Kind = ReportedStatementKind.CashFlow,
                    RoleUri = "http://example.com/role/CashFlow",
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    PrimaryPeriodEnd = YearEnd,
                    Form = DocumentType.TenK,
                    FiledDate = Filed,
                    Scale = 1_000,
                    Payload = System.IO.File.ReadAllText(
                        Path.Combine(
                            AppContext.BaseDirectory,
                            "TestAssets",
                            "ReportedStatements",
                            "Presented",
                            statement + ".json"
                        )
                    ),
                }
            );
        foreach (var (tag, millions) in figures)
        {
            var concepts = DbContext.Set<FinancialConcept>();
            var concept = concepts.Local.SingleOrDefault(row =>
                row.Taxonomy == FactTaxonomy.UsGaap && row.Tag == tag
            );
            if (concept == null)
            {
                concept = new FinancialConcept
                {
                    Id = Guid.NewGuid(),
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                };
                concepts.Add(concept);
            }
            DbContext
                .Set<FinancialFact>()
                .Add(
                    new FinancialFact
                    {
                        Id = Guid.NewGuid(),
                        EquityIssuerId = issuer.Id,
                        FinancialConceptId = concept.Id,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = YearStart,
                        PeriodEnd = YearEnd,
                        Value = millions * 1_000_000m,
                        FiscalYear = 2025,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Form = DocumentType.TenK,
                        FiledDate = Filed,
                        AccessionNumber = accession,
                        DimensionsKey = "",
                    }
                );
        }
        await DbContext.SaveChangesAsync();
        return issuer.Id;
    }

    private Task SeedFix() =>
        Seed(
            "FIX",
            "0001104659-26-017530",
            "fix-10k-2025-cashflow",
            ("DepreciationAndAmortization", 62.4m),
            ("Depreciation", 62.379m),
            ("AmortizationOfIntangibleAssets", 79.58m),
            ("NetCashProvidedByUsedInOperatingActivities", 1_186.356m)
        );

    private Task SeedGartner() =>
        Seed(
            "IT",
            "0000749251-26-000112",
            "it-10k-2025-cashflow",
            ("PaymentsForCapitalImprovements", 115.142m),
            ("NetCashProvidedByUsedInOperatingActivities", 1_290.365m)
        );

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetFinancialFact_ATotalThatRepeatsTheDepreciationLine_ReadsBothLines(
        bool anchors,
        bool calculations
    )
    {
        await SeedFix();

        var result = await FactsSut(anchors, calculations)
            .GetFinancialFact("FIX", "depreciation-and-amortization");

        result.Should().Contain("141,959,000 " + DepreciationTotal.SumMarker);
        result.Should().NotContain("62,400,000");
    }

    [Fact]
    public async Task GetFinancialStatement_ATotalThatRepeatsTheDepreciationLine_ReadsBothLines()
    {
        await SeedFix();

        var result = await StatementSut()
            .GetFinancialStatement("FIX", statement: "cashflow", year: 2025, period: "FY");

        result.Should().Contain("141,959,000").And.NotContain("62,400,000");
    }

    // A restatement of twice every figure, filed a year later: its total would settle the period, so the sum stands on
    // the report's own day only while nothing filed after it is read.
    [Fact]
    public async Task GetFinancialStatement_AsOfTheReportsDay_ReadsBothLinesWithoutItsRestatement()
    {
        await SeedFix();
        foreach (var fact in await DbContext.Set<FinancialFact>().ToListAsync())
        {
            var restated = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
            restated.Value *= 2;
            restated.FiledDate = Filed.AddYears(1);
            restated.AccessionNumber = "restated";
            DbContext.Add(restated);
        }
        await DbContext.SaveChangesAsync();
        Task<string> CashFlow(string asOf) =>
            StatementSut()
                .GetFinancialStatement(
                    "FIX",
                    statement: "cashflow",
                    year: 2025,
                    period: "FY",
                    asOf: asOf
                );

        (await CashFlow("2026-02-19")).Should().Contain("141,959,000").And.NotContain("62,400,000");
        (await CashFlow(null)).Should().NotContain("141,959,000");
    }

    [Fact]
    public async Task CompareFinancialFact_ATotalThatRepeatsTheDepreciationLine_ComparesBothLines()
    {
        await SeedFix();

        var result = await FactsSut()
            .CompareFinancialFact(
                ["FIX"],
                "depreciation-and-amortization",
                fiscalYear: 2025,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("141,959,000").And.NotContain("62,400,000");
    }

    [Fact]
    public async Task LoadReportedSums_SharedAccession_MatchesSeparateCashFlowReads()
    {
        const string joint = "0001104659-26-017530";
        (string Tag, decimal Millions)[] parts =
        [
            ("Depreciation", 62.379m),
            ("AmortizationOfIntangibleAssets", 79.58m),
        ];
        var parent = await Seed("PARENT", joint, "fix-10k-2025-cashflow", parts);
        var other = await Seed("SUB", joint, "it-10k-2025-cashflow", parts);

        var stored = DbContext.Set<ReportedFinancialStatement>().Local.ToList();
        foreach (var statement in stored)
        {
            var filer = statement.EquityIssuerId == parent;
            statement.Document.XbrlContent = statement.Document.Content;
            DbContext.Add(
                new IssuerCoverStatement
                {
                    Document = statement.Document,
                    EquityIssuerId = statement.EquityIssuerId,
                    AccessionNumber = joint,
                    Form = statement.Form,
                    RegistrantRole = filer
                        ? FilingRegistrantRole.Filer
                        : FilingRegistrantRole.CoRegistrant,
                    RegistrantMember = filer ? null : "filer:SubsidiaryMember",
                }
            );
        }
        await DbContext.SaveChangesAsync();

        var statements = new ReportedFinancialStatementRepository(DbContext);
        foreach (var statement in stored)
        {
            var ownership = await statements.GetOwnership(statement.Document).SingleAsync();
            statement.Document.ReportedStatementsParseVersion =
                Document.ReportedStatementsParserVersion;
            statement.Document.ReportedStatementsOwnershipKey = ownership.Key;
            statement.OwnershipKey = ownership.Key;
        }
        await DbContext.SaveChangesAsync();
        (await statements.GetAll().CountAsync()).Should().Be(2);

        Task<List<FinancialFact>> Read(params Guid[] issuerIds) =>
            DepreciationTotalFacts.LoadReportedSums(
                new FinancialFactRepository(DbContext),
                new FinancialConceptRepository(DbContext),
                new FinancialConceptAnchorRepository(DbContext),
                issuerIds
            );
        var parentOnly = await Read(parent);
        var otherOnly = await Read(other);
        var batch = await Read(parent, other);

        parentOnly.Should().ContainSingle().Which.Value.Should().Be(141_959_000m);
        otherOnly.Should().BeEmpty();
        batch
            .Select(sum => (sum.EquityIssuerId, sum.Value))
            .Should()
            .BeEquivalentTo(
                parentOnly.Concat(otherOnly).Select(sum => (sum.EquityIssuerId, sum.Value))
            );
    }

    // The same filing stored under a subsidiary too, which tags the same figures: FIX's statement says nothing about the
    // subsidiary, whose own was not captured, so it keeps the total it tags.
    [Fact]
    public async Task CompareFinancialFact_IssuersSharingAFiling_AreEachReadFromTheirOwnStatement()
    {
        await SeedFix();
        var subsidiary = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "SUBS",
            Name: "SUBS"
        );
        DbContext.Set<EquityIssuer>().Add(subsidiary);
        foreach (var fact in await DbContext.Set<FinancialFact>().ToListAsync())
        {
            var copy = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
            copy.EquityIssuerId = subsidiary.Id;
            DbContext.Add(copy);
        }
        await DbContext.SaveChangesAsync();

        var result = await FactsSut()
            .CompareFinancialFact(
                ["FIX", "SUBS"],
                "depreciation-and-amortization",
                fiscalYear: 2025,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("141,959,000").And.Contain("62,400,000");
    }

    // The seed holds no concept of the alias, so only the stand-in can answer.
    [Fact]
    public async Task GetFinancialFact_CapitalImprovementsTheStatementPresentsAsCapex_ReadsThemLabelled()
    {
        await SeedGartner();
        var capex = AnchoredStandIns.CapitalImprovements;

        var result = await FactsSut().GetFinancialFact("IT", "capital-expenditures");

        result.Should().Contain("115,142,000 " + capex.Marker);
        result.Should().Contain(capex.Marker + ": " + capex.Note);
    }

    [Fact]
    public async Task CompareFinancialFact_CapitalImprovementsTheStatementPresentsAsCapex_ComparesThemLabelled()
    {
        await SeedGartner();
        var capex = AnchoredStandIns.CapitalImprovements;

        var result = await FactsSut()
            .CompareFinancialFact(
                ["IT"],
                "capital-expenditures",
                fiscalYear: 2025,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("115,142,000");
        result.Should().Contain(capex.Marker + ": " + capex.Note);
    }

    // An alias whose stand-ins find nothing, with no concept of its own, answers as before they were read.
    [Fact]
    public async Task GetFinancialFact_AStandInAliasNothingStates_SaysNothingIsIngested()
    {
        await SeedGartner();

        var result = await FactsSut().GetFinancialFact("IT", "interest-expense");

        result.Should().Contain("No 'interest-expense' data has been ingested for IT.");
    }

    [Fact]
    public async Task CompareFinancialFact_AStandInAliasNothingStates_SaysNothingIsIngested()
    {
        await SeedGartner();

        var result = await FactsSut()
            .CompareFinancialFact(["IT"], "interest-expense", fiscalYear: 2025, fiscalPeriod: "FY");

        result.Should().Contain("No 'interest-expense' data has been ingested.");
    }

    [Fact]
    public async Task GetFinancialStatement_CapitalImprovementsTheStatementPresentsAsCapex_StatesTheBasis()
    {
        await SeedGartner();

        var result = await StatementSut()
            .GetFinancialStatement("IT", statement: "cashflow", year: 2025, period: "FY");

        result.Should().Contain("115,142,000");
        result.Should().Contain("| " + AnchoredStandIns.CapitalImprovements.Basis + " |");
    }
}
