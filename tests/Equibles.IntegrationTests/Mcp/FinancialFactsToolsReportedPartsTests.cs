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
/// Figures a company states only in parts, on the fact tools and the statements, against Postgres. Live repros, in
/// millions of euros: Legrand's FY2025 report states its depreciation and amortization only in four lines of its own
/// under the IFRS add-back that includes impairment (146.6, 145.3, 23.7 and 93.5), Safran's in one line that also holds
/// provisions (1,818), and Wolters Kluwer's 31 December 2025 balance sheet states short-term debt only as current bonds
/// (500) and other current borrowings (221), beside current lease liabilities (57), in a report stored twice, of which
/// only the copy filed last stores anchors, none of them a borrowing. The alias answered nothing for each.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsReportedPartsTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsReportedPartsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static readonly AnchoredStandIn Debt = AnchoredStandIns.ShortTermDebt;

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

    private EquityIssuer Issuer(string ticker, string name, string lei)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: name,
            LegalEntityIdentifier: lei
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        return issuer;
    }

    private Document Report(EquityIssuer issuer, string accession, DateOnly filed)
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
            ReportingDate = filed,
            ReportingForDate = new DateOnly(2025, 12, 31),
            AccessionNumber = accession,
        };
        DbContext.Add(report);
        return report;
    }

    private void Add(
        Document report,
        FinancialConcept concept,
        decimal millions,
        bool balance = false
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = report.Issuer.Id,
                    FinancialConceptId = concept.Id,
                    Document = report,
                    Unit = "EUR",
                    PeriodType = balance ? FactPeriodType.Instant : FactPeriodType.Duration,
                    PeriodStart = balance ? new DateOnly(2025, 12, 31) : new DateOnly(2025, 1, 1),
                    PeriodEnd = new DateOnly(2025, 12, 31),
                    Value = millions * 1_000_000m,
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.EsefAnnualReport,
                    FiledDate = report.ReportingDate,
                    AccessionNumber = report.AccessionNumber,
                    DimensionsKey = "",
                }
            );

    private void Anchor(
        Document report,
        FinancialConcept own,
        FinancialConcept ifrs,
        bool ifrsIsWider = true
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

    // The alias's own lines are ingested for other filers, never for these.
    private async Task SeedDepreciation(decimal? legrandInventoryImpairment = null)
    {
        Concept("DepreciationAndAmortisationExpense");
        var withImpairment = Concept(ReportedDepreciationParts.WithImpairmentTag);
        var goodwillImpairment = Concept(
            "AdjustmentsForImpairmentLossRecognisedInProfitOrLossGoodwill"
        );
        var operatingCashFlow = Concept("CashFlowsFromUsedInOperatingActivities");

        var legrand = Report(
            Issuer("LR", "Legrand", "969500XXRPGD7HCAFA90"),
            "969500XXRPGD7HCAFA90-20251231-FR",
            new DateOnly(2026, 4, 9)
        );
        foreach (
            var (tag, millions) in new[]
            {
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfTangibleAssets", 146.6m),
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfIntangibleAssets", 145.3m),
                (
                    "legrand:AdjustmentsForDepreciationAndAmortisationOfCapitalizedDevelopmentCosts",
                    23.7m
                ),
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfRightOfUseAssets", 93.5m),
            }
        )
        {
            var line = Concept(tag, FactTaxonomy.Custom);
            Add(legrand, line, millions);
            Anchor(legrand, line, withImpairment);
        }
        Add(legrand, goodwillImpairment, 0m);
        Add(legrand, operatingCashFlow, 1_900m);
        if (legrandInventoryImpairment is { } inventoryImpairment)
        {
            var inventories = Concept(
                "AdjustmentsForImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLossInventories"
            );
            Add(legrand, inventories, inventoryImpairment);
        }

        var safran = Report(
            Issuer("SAF", "Safran", "969500UIC89GT3UL7L24"),
            "969500UIC89GT3UL7L24-20251231-FR",
            new DateOnly(2026, 4, 7)
        );
        var bundle = Concept(
            "safran:AdjustmentsForProvisionsDepreciationAndAmortisationExpense",
            FactTaxonomy.Custom
        );
        Add(safran, bundle, 1_818m);
        Anchor(safran, bundle, withImpairment, ifrsIsWider: false);
        Add(safran, operatingCashFlow, 4_000m);
        await DbContext.SaveChangesAsync();
    }

    private async Task SeedDebt()
    {
        Concept("CurrentBorrowings");
        var bonds = Concept("CurrentBondsIssuedAndCurrentPortionOfNoncurrentBondsIssued");
        var otherBorrowings = Concept(
            "OtherCurrentBorrowingsAndCurrentPortionOfOtherNoncurrentBorrowings"
        );
        var leases = Concept("CurrentLeaseLiabilities");
        var currentLiabilities = Concept("CurrentLiabilities");
        var deferredIncome = Concept("CurrentDeferredIncomeIncludingCurrentContractLiabilities");
        var issuer = Issuer("WKL", "Wolters Kluwer", "724500TEM53I0U077B74");
        var anchored = Report(
            issuer,
            "724500TEM53I0U077B74-20251231-NL",
            new DateOnly(2026, 3, 18)
        );
        foreach (
            var report in new[]
            {
                anchored,
                Report(issuer, "3c945d776ac6491287379edb8f3c7c6d", new DateOnly(2026, 3, 11)),
            }
        )
        {
            Add(report, bonds, 500m, balance: true);
            Add(report, otherBorrowings, 221m, balance: true);
            Add(report, leases, 57m, balance: true);
            Add(report, currentLiabilities, 4_058m, balance: true);
        }
        var ownDeferredIncome = Concept(
            "wolt:wklDeferredIncomeClassifiedAsCurrent",
            FactTaxonomy.Custom
        );
        Add(anchored, ownDeferredIncome, 1_911m, balance: true);
        Anchor(anchored, ownDeferredIncome, deferredIncome);
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetFinancialFact_LegrandLinesOnly_ReturnsTheirSumLabelledWithImpairment()
    {
        await SeedDepreciation();

        var result = await FactsSut().GetFinancialFact("LR", DepreciationTotal.Alias);

        var footnote = DepreciationTotal.ImpairmentSumMarker + ": " + DepreciationTotal.SumNote;
        result.Should().Contain("409,100,000 " + DepreciationTotal.ImpairmentSumMarker);
        result.Should().Contain(footnote);
    }

    // Made up: an inventory write-down is not the impairment Legrand's lines may include.
    [Fact]
    public async Task GetFinancialFact_LegrandLinesBesideAnInventoryImpairment_ReturnsTheirSum()
    {
        await SeedDepreciation(legrandInventoryImpairment: 12m);

        var result = await FactsSut().GetFinancialFact("LR", DepreciationTotal.Alias);

        result.Should().Contain("409,100,000 " + DepreciationTotal.ImpairmentSumMarker);
    }

    [Fact]
    public async Task GetFinancialFact_SafranLineBundlingProvisions_ReturnsNoFigure()
    {
        await SeedDepreciation();

        var result = await FactsSut().GetFinancialFact("SAF", DepreciationTotal.Alias);

        result.Should().NotContain("1,818,000,000");
        result.Should().NotContain(DepreciationTotal.SumNote);
    }

    [Fact]
    public async Task GetFinancialStatement_LegrandLinesOnly_CashFlowReadsTheSumWithBothNotes()
    {
        await SeedDepreciation();

        var result = await StatementSut()
            .GetFinancialStatement("LR", statement: "cashflow", year: 2025, period: "FY");

        result.Should().Contain("409,100,000");
        result.Should().Contain("Sum of reported parts, incl. impairment");
        result.Should().Contain(DepreciationTotal.SumNote);
        result.Should().Contain(DepreciationTotal.ImpairmentNote);
    }

    [Fact]
    public async Task CompareFinancialFact_LegrandLinesOnly_ComparesTheSum()
    {
        await SeedDepreciation();

        var result = await FactsSut()
            .CompareFinancialFact(
                ["LR", "SAF"],
                DepreciationTotal.Alias,
                fiscalYear: 2025,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("409,100,000");
        result.Should().NotContain("1,818,000,000");
    }

    [Fact]
    public async Task GetFinancialFact_WoltersKluwerBorrowingsByType_ReturnsOneSumWithoutLeases()
    {
        await SeedDebt();

        var result = await FactsSut().GetFinancialFact("WKL", Debt.Alias);

        var rows = result.Split('\n').Where(line => line.Contains("721,000,000 " + Debt.Marker));
        rows.Should().ContainSingle();
        result.Should().NotContain("778,000,000");
        result.Should().Contain(Debt.Marker + ": " + Debt.Note);
    }

    [Fact]
    public async Task CompareFinancialFact_WoltersKluwerBorrowingsByType_ComparesTheSum()
    {
        await SeedDebt();

        var result = await FactsSut()
            .CompareFinancialFact(["WKL"], Debt.Alias, fiscalYear: 2025, fiscalPeriod: "FY");

        result.Should().Contain("721,000,000");
        result.Should().Contain(Debt.Marker + ": " + Debt.Note);
    }

    [Fact]
    public async Task GetFinancialStatement_WoltersKluwerBorrowingsByType_BalanceSheetReadsTheSum()
    {
        await SeedDebt();

        var result = await StatementSut()
            .GetFinancialStatement("WKL", statement: "balance", year: 2025, period: "FY");

        result.Should().Contain("721,000,000");
        result.Should().Contain(Debt.Note);
    }

    // Only the copy filed a week later stores the anchors a sum needs, so a day between the two reads none.
    [Fact]
    public async Task GetFinancialStatement_AsOfADayBeforeTheAnchoredCopy_ReadsNoSumOfIt()
    {
        await SeedDebt();

        var result = await StatementSut()
            .GetFinancialStatement(
                "WKL",
                statement: "balance",
                year: 2025,
                period: "FY",
                asOf: "2026-03-17"
            );

        result.Should().Contain("4,058,000,000").And.NotContain("721,000,000");
    }
}
