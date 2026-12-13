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
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Chevron's newer tags on the fact tools and the statements, against Postgres, from its FY2025 10-K (USD millions):
/// it tags interest only as InterestExpenseDebt (1,217), property only combined with finance lease assets (219,729)
/// and long-term debt only combined with lease obligations (39,781), so the aliases read nothing for those years. Its
/// DebtCurrent (10,918) is a note total that still holds the 9,941 it reclassifies as long-term debt; the balance
/// sheet shows short-term debt of 977. The statements are the 10-K's own, recorded from production.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsPresentedLineTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsPresentedLineTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private const string AnnualReport = "0000093410-26-000078";
    private const string OlderReport = "0000093410-22-000008";
    private static readonly DateOnly YearEnd = new(2025, 12, 31);
    private static readonly DateOnly PriorYearEnd = new(2024, 12, 31);
    private static readonly DateOnly Filed = new(2026, 2, 20);

    private FinancialFactsTools FactsSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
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

    private FinancialConcept Concept(string tag)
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
        EquityIssuer issuer,
        FinancialConcept concept,
        DateOnly start,
        DateOnly end,
        decimal millions,
        string accession = AnnualReport,
        int fiscalYear = 2025
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = start == end ? FactPeriodType.Instant : FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = millions * 1_000_000m,
                    FiscalYear = fiscalYear,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenK,
                    FiledDate = accession == AnnualReport ? Filed : new DateOnly(2022, 2, 24),
                    AccessionNumber = accession,
                    DimensionsKey = "",
                }
            );

    private void AddStatement(
        EquityIssuer issuer,
        Document report,
        ReportedStatementKind kind,
        string asset
    ) =>
        DbContext
            .Set<ReportedFinancialStatement>()
            .Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer.Id,
                    Document = report,
                    AccessionNumber = AnnualReport,
                    Kind = kind,
                    RoleUri = "http://www.chevron.com/role/" + kind,
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    PrimaryPeriodEnd = YearEnd,
                    Form = DocumentType.TenK,
                    FiledDate = Filed,
                    Scale = 1_000_000,
                    Payload = System.IO.File.ReadAllText(
                        Path.Combine(
                            AppContext.BaseDirectory,
                            "TestAssets",
                            "ReportedStatements",
                            "Presented",
                            asset + ".json"
                        )
                    ),
                }
            );

    private async Task Seed()
    {
        var chevron = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "CVX",
            Name: "Chevron Corp"
        );
        DbContext.Set<EquityIssuer>().Add(chevron);
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes("10-K") };
        var file = new File
        {
            Name = "filing",
            Extension = "txt",
            ContentType = "text/plain",
            Size = content.Bytes.Length,
            FileContent = content,
        };
        DbContext.Set<File>().Add(file);
        var report = new Document
        {
            Issuer = chevron,
            Content = file,
            DocumentType = DocumentType.TenK,
            AccessionNumber = AnnualReport,
            ReportingDate = Filed,
            ReportingForDate = YearEnd,
            LineCount = 1,
        };
        DbContext.Set<Document>().Add(report);
        AddStatement(chevron, report, ReportedStatementKind.Income, "cvx-10k-2025-income");
        AddStatement(chevron, report, ReportedStatementKind.BalanceSheet, "cvx-10k-2025-balance");

        var revenue = Concept("RevenueFromContractWithCustomerExcludingAssessedTax");
        AddFact(chevron, revenue, new DateOnly(2025, 1, 1), YearEnd, 184_432m);
        Concept("InterestExpense");
        var interestOnDebt = Concept("InterestExpenseDebt");
        AddFact(chevron, interestOnDebt, new DateOnly(2025, 1, 1), YearEnd, 1_217m);
        AddFact(chevron, interestOnDebt, new DateOnly(2024, 1, 1), PriorYearEnd, 594m);
        Concept("PropertyPlantAndEquipmentNet");
        var property = Concept(
            "PropertyPlantAndEquipmentAndFinanceLeaseRightOfUseAssetAfterAccumulatedDepreciationAndAmortization"
        );
        AddFact(chevron, property, YearEnd, YearEnd, 219_729m);
        Concept("LongTermDebtNoncurrent");
        var longTermDebt = Concept("LongTermDebt");
        AddFact(
            chevron,
            longTermDebt,
            new DateOnly(2021, 12, 31),
            new DateOnly(2021, 12, 31),
            25_676m,
            OlderReport,
            2021
        );
        var debtWithLeases = Concept(
            "LongTermDebtAndCapitalLeaseObligationsIncludingCurrentMaturities"
        );
        AddFact(chevron, debtWithLeases, YearEnd, YearEnd, 39_781m);
        var debtCurrent = Concept("DebtCurrent");
        var longTermDebtCurrent = Concept("LongTermDebtCurrent");
        var shortTermBorrowings = Concept("ShortTermBorrowings");
        var refinanced = Concept("ShortTermDebtRefinancedAmount");
        foreach (
            var (date, note, currentPortion, face, reclassified) in new[]
            {
                (YearEnd, 10_918m, 2_345m, 977m, 9_941m),
                (PriorYearEnd, 12_656m, 4_012m, 4_406m, 8_250m),
            }
        )
        {
            AddFact(chevron, debtCurrent, date, date, note);
            AddFact(chevron, longTermDebtCurrent, date, date, currentPortion);
            AddFact(chevron, shortTermBorrowings, date, date, face);
            // Chevron tags the reclassified amount over the year that ends on the balance sheet date.
            AddFact(chevron, refinanced, new DateOnly(date.Year, 1, 1), date, reclassified);
        }
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetFinancialFact_InterestOnDebtTheIncomeStatementPresents_ReadsItUnmarked()
    {
        await Seed();

        var result = await FactsSut().GetFinancialFact("CVX", "interest-expense");

        result.Should().Contain("1,217,000,000");
        result.Should().NotContain("(incl.");
    }

    [Fact]
    public async Task GetFinancialFact_PropertyWithFinanceLeases_ReadsItLabelled()
    {
        await Seed();
        var property = AnchoredStandIns.PropertyPlantAndEquipment;

        var result = await FactsSut().GetFinancialFact("CVX", "property-plant-and-equipment");

        result.Should().Contain("219,729,000,000 " + property.Marker);
        result.Should().Contain(property.Marker + ": " + property.Note);
    }

    // The stated FY2021 figure stays unmarked beside the labelled lease-inclusive one, so the change of measure shows.
    [Fact]
    public async Task GetFinancialFact_DebtWithLeases_ReadsItLabelledBesideTheStatedYears()
    {
        await Seed();
        var debt = AnchoredStandIns.LongTermDebtWithLeases;

        var result = await FactsSut().GetFinancialFact("CVX", "long-term-debt");

        result.Should().Contain("39,781,000,000 " + debt.Marker);
        result.Should().Contain("25,676,000,000");
        result.Should().NotContain("25,676,000,000 " + debt.Marker);
    }

    [Fact]
    public async Task GetFinancialFact_ReclassificationDates_ReadTheBalanceSheetsShortTermDebt()
    {
        await Seed();

        var result = await FactsSut().GetFinancialFact("CVX", "short-term-debt");

        result.Should().Contain("977,000,000");
        result.Should().Contain("4,406,000,000");
        result.Should().NotContain("10,918,000,000");
        result.Should().NotContain("12,656,000,000");
    }

    // Made up from Exelon's 4,710M, which one filing tags below zero: a later filing corrects the sign, so the latest
    // reading takes it, and the original one, filed four years before, has no figure to show.
    [Fact]
    public async Task GetFinancialFact_ASignALaterFilingCorrects_ReadsItOnlyAsLatest()
    {
        await Seed();
        var chevron = DbContext.Set<EquityIssuer>().Single();
        var maturities = DbContext
            .Set<FinancialConcept>()
            .Single(c => c.Tag == "LongTermDebtCurrent");
        var date = new DateOnly(2021, 12, 31);
        AddFact(chevron, maturities, date, date, -4_710m, OlderReport, 2021);
        AddFact(chevron, maturities, date, date, 4_710m, AnnualReport, 2021);
        await DbContext.SaveChangesAsync();

        var latest = await FactsSut().GetFinancialFact("CVX", "short-term-debt");
        var original = await FactsSut()
            .GetFinancialFact("CVX", "short-term-debt", asOriginallyReported: true);

        latest.Should().Contain("4,710,000,000").And.NotContain("-4,710,000,000");
        original.Should().NotContain("4,710,000,000").And.Contain("977,000,000");
    }

    [Fact]
    public async Task GetFinancialStatement_BalanceSheet_ShowsThePresentedLinesWithTheirBasis()
    {
        await Seed();

        var result = await StatementSut()
            .GetFinancialStatement("CVX", statement: "balance", year: 2025, period: "FY");

        result.Should().Contain("977,000,000");
        result.Should().NotContain("10,918,000,000");
        result.Should().Contain("39,781,000,000");
        result.Should().Contain("| Includes finance lease obligations |");
        result.Should().Contain("219,729,000,000");
        result.Should().Contain("| Includes finance lease assets |");
    }

    [Fact]
    public async Task GetFinancialStatement_IncomeStatement_ShowsTheInterestLine()
    {
        await Seed();

        var result = await StatementSut()
            .GetFinancialStatement("CVX", statement: "income", year: 2025, period: "FY");

        result.Should().Contain("1,217,000,000");
    }

    [Fact]
    public async Task CompareFinancialFact_InterestOnDebt_ComparesIt()
    {
        await Seed();

        var result = await FactsSut()
            .CompareFinancialFact(
                ["CVX"],
                "interest-expense",
                fiscalYear: 2025,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("1,217,000,000");
    }

    // A comparison reads only the asked year's statements (AnchoredStandInFacts.FiscalStamps), and that year still
    // folds as the whole history does: the face short-term debt on the reclassification date, and the debt line
    // combined with finance leases, labelled.
    [Fact]
    public async Task CompareFinancialFact_ShortTermDebtOnAReclassificationDate_ComparesTheBalanceSheetLine()
    {
        await Seed();

        var result = await FactsSut()
            .CompareFinancialFact(["CVX"], "short-term-debt", fiscalYear: 2025, fiscalPeriod: "FY");

        result.Should().Contain("977,000,000").And.NotContain("10,918,000,000");
    }

    [Fact]
    public async Task CompareFinancialFact_DebtWithLeases_ComparesItLabelled()
    {
        await Seed();

        var result = await FactsSut()
            .CompareFinancialFact(["CVX"], "long-term-debt", fiscalYear: 2025, fiscalPeriod: "FY");

        result
            .Should()
            .Contain("39,781,000,000")
            .And.Contain(AnchoredStandIns.LongTermDebtWithLeases.Marker);
    }
}
