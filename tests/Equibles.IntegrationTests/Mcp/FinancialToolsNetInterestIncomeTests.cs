using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Equibles.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Normalized net interest income selection across MCP fact history, peer comparison,
/// statement and web financials tab readers when a filing tags gross interest income under
/// <c>InterestIncomeExpenseNet</c>.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialToolsNetInterestIncomeTests : ParadeDbMcpTestBase
{
    public FinancialToolsNetInterestIncomeTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialFactsTools FactsSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            new DocumentRepository(DbContext)
        );

    private FinancialStatementTools StatementSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(DbContext)
        );

    private StockTabService TabSut() =>
        new(
            new InstitutionalHoldingRepository(DbContext),
            new InstitutionalHolderRepository(DbContext),
            new DailyShortVolumeRepository(DbContext),
            new ShortInterestRepository(DbContext),
            new FailToDeliverRepository(DbContext),
            new DocumentRepository(DbContext),
            new InsiderTransactionRepository(DbContext),
            new Form144FilingRepository(DbContext),
            new FormDFilingRepository(DbContext),
            new NCenFilingRepository(DbContext),
            new NportFilingRepository(DbContext),
            new CongressionalTradeRepository(DbContext),
            new EquityDailyStockPriceRepository(DbContext),
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext)
        );

    private readonly Dictionary<string, FinancialConcept> _concepts = new(StringComparer.Ordinal);

    private FinancialConcept Concept(string tag)
    {
        if (_concepts.TryGetValue(tag, out var existing))
            return existing;
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        _concepts[tag] = concept;
        return concept;
    }

    private void AddFact(
        EquityIssuer stock,
        string tag,
        DateOnly start,
        DateOnly end,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod,
        decimal value,
        string accession,
        DateOnly filed,
        DocumentType form,
        string unit = "USD",
        string dimensionsKey = ""
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = Concept(tag).Id,
                    Unit = unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = value,
                    FiscalYear = fiscalYear,
                    FiscalPeriod = fiscalPeriod,
                    Form = form,
                    FiledDate = filed,
                    AccessionNumber = accession,
                    DimensionsKey = dimensionsKey,
                }
            );

    private void AddColumn(
        EquityIssuer stock,
        string accession,
        DocumentType form,
        string filed,
        string start,
        string end,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod,
        params (string Tag, decimal Thousands)[] lines
    )
    {
        var s = DateOnly.Parse(start);
        var e = DateOnly.Parse(end);
        var f = DateOnly.Parse(filed);
        foreach (var (tag, thousands) in lines)
            AddFact(
                stock,
                tag,
                s,
                e,
                fiscalYear,
                fiscalPeriod,
                thousands * 1_000m,
                accession,
                f,
                form
            );
    }

    private async Task<(EquityIssuer QuarterlyBank, EquityIssuer AnnualBank)> SeedEightPeriods()
    {
        var bankA = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKA",
            Name: "Regional Bank Alpha",
            Cik: "0000900001"
        );
        var bankB = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKB",
            Name: "Regional Bank Beta",
            Cik: "0000900002"
        );
        DbContext.Set<EquityIssuer>().AddRange(bankA, bankB);

        const string nii = "InterestIncomeExpenseNet";
        const string nonii = "NoninterestIncome";
        const string gross = "InterestAndDividendIncomeOperating";
        const string ie = "InterestExpense";
        const string after = "InterestIncomeExpenseAfterProvisionForLoanLoss";
        const string prov = "ProvisionForLoanAndLeaseLosses";
        const string prov2 = "ProvisionForLoanLeaseAndOtherLosses";
        const string cost = "NoninterestExpense";
        const string pretax =
            "IncomeLossFromContinuingOperationsBeforeIncomeTaxesMinorityInterestAndIncomeLossFromEquityMethodInvestments";
        const string pretax3 = "ResultsOfOperationsIncomeBeforeIncomeTaxes";
        const string property = "GainsLossesOnSalesOfOtherRealEstate";
        const string gains3 = "TradingActivityGainsAndLossesNet";

        // Bank A: 2012 Q1-Q3 (exact direct), 2012 Q4 & 2013 Q4 (derived-only).
        // 2012 Q1..Q4 also carry an earlier 2013-02-25 10-K repeat without after-provision.
        AddColumn(
            bankA,
            "0000900001-12-000010",
            DocumentType.TenQ,
            "2012-05-10",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            (nii, 33_321),
            (nonii, 13_069),
            (gross, 39_140),
            (ie, 5_819),
            (after, 24_049),
            (prov, 9_272)
        );
        AddColumn(
            bankA,
            "0000900001-12-000020",
            DocumentType.TenQ,
            "2012-08-02",
            "2012-04-01",
            "2012-06-30",
            2012,
            SecFiscalPeriod.Q2,
            (nii, 33_819),
            (nonii, 12_531),
            (gross, 39_370),
            (ie, 5_551),
            (after, 26_796),
            (prov, 7_023)
        );
        AddColumn(
            bankA,
            "0000900001-12-000030",
            DocumentType.TenQ,
            "2012-11-02",
            "2012-07-01",
            "2012-09-30",
            2012,
            SecFiscalPeriod.Q3,
            (nii, 33_795),
            (nonii, 14_746),
            (gross, 38_820),
            (ie, 5_025),
            (after, 31_490),
            (prov, 2_305)
        );
        // 2013-02-25 10-K repeats gross amounts for 2012 Q1..Q4 without after-provision.
        AddColumn(
            bankA,
            "0000900001-13-000001",
            DocumentType.TenK,
            "2013-02-25",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            (nii, 39_140),
            (nonii, 12_229),
            (ie, 5_819),
            (prov, 9_272),
            (cost, 32_783),
            (pretax3, 4_335),
            (gains3, 840)
        );
        AddColumn(
            bankA,
            "0000900001-13-000001",
            DocumentType.TenK,
            "2013-02-25",
            "2012-04-01",
            "2012-06-30",
            2012,
            SecFiscalPeriod.Q2,
            (nii, 39_370),
            (nonii, 12_525),
            (ie, 5_551),
            (prov, 7_023),
            (cost, 29_344),
            (pretax3, 9_983),
            (gains3, 6)
        );
        AddColumn(
            bankA,
            "0000900001-13-000001",
            DocumentType.TenK,
            "2013-02-25",
            "2012-07-01",
            "2012-09-30",
            2012,
            SecFiscalPeriod.Q3,
            (nii, 38_820),
            (nonii, 12_576),
            (ie, 5_025),
            (prov, 2_305),
            (cost, 31_018),
            (pretax3, 15_218),
            (gains3, 2_170)
        );
        AddColumn(
            bankA,
            "0000900001-13-000001",
            DocumentType.TenK,
            "2013-02-25",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.Q4,
            (nii, 38_920),
            (nonii, 11_565),
            (ie, 4_629),
            (prov, 4_215),
            (cost, 29_717),
            (pretax3, 11_924)
        );
        // 2013 10-Qs carry exact direct comparative figures for 2012 Q1..Q3.
        AddColumn(
            bankA,
            "0000900001-13-000010",
            DocumentType.TenQ,
            "2013-05-01",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            (nii, 33_321),
            (nonii, 13_069),
            (gross, 39_140),
            (ie, 5_819),
            (after, 24_049),
            (prov, 9_272)
        );
        AddColumn(
            bankA,
            "0000900001-13-000020",
            DocumentType.TenQ,
            "2013-08-01",
            "2012-04-01",
            "2012-06-30",
            2012,
            SecFiscalPeriod.Q2,
            (nii, 33_819),
            (nonii, 12_531),
            (gross, 39_370),
            (ie, 5_551),
            (after, 26_796),
            (prov, 7_023)
        );
        AddColumn(
            bankA,
            "0000900001-13-000030",
            DocumentType.TenQ,
            "2013-10-31",
            "2012-07-01",
            "2012-09-30",
            2012,
            SecFiscalPeriod.Q3,
            (nii, 33_795),
            (nonii, 14_746),
            (gross, 38_820),
            (ie, 5_025),
            (after, 31_490),
            (prov, 2_305)
        );
        // 2014-02-21 10-K proves gross-as-net across 2012 Q1..Q4 and 2013 Q4.
        AddColumn(
            bankA,
            "0000900001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            (nii, 39_140),
            (nonii, 12_229),
            (ie, 5_819),
            (after, 24_049),
            (prov, 9_272),
            (cost, 32_783),
            (pretax3, 4_335),
            (gains3, 840)
        );
        AddColumn(
            bankA,
            "0000900001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-04-01",
            "2012-06-30",
            2012,
            SecFiscalPeriod.Q2,
            (nii, 39_370),
            (nonii, 12_525),
            (ie, 5_551),
            (after, 26_796),
            (prov, 7_023),
            (cost, 29_344),
            (pretax3, 9_983),
            (gains3, 6)
        );
        AddColumn(
            bankA,
            "0000900001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-07-01",
            "2012-09-30",
            2012,
            SecFiscalPeriod.Q3,
            (nii, 38_820),
            (nonii, 12_576),
            (ie, 5_025),
            (after, 31_490),
            (prov, 2_305),
            (cost, 31_018),
            (pretax3, 15_218),
            (gains3, 2_170)
        );
        AddColumn(
            bankA,
            "0000900001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.Q4,
            (nii, 38_920),
            (nonii, 11_565),
            (ie, 4_629),
            (after, 30_076),
            (prov, 4_215),
            (cost, 29_717),
            (pretax3, 11_924)
        );
        AddColumn(
            bankA,
            "0000900001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2013-10-01",
            "2013-12-31",
            2013,
            SecFiscalPeriod.Q4,
            (nii, 38_779),
            (nonii, 11_312),
            (ie, 3_125),
            (after, 34_092),
            (prov, 1_562),
            (cost, 29_447),
            (pretax3, 15_957)
        );

        // Bank B: FY2009 (exact direct), FY2010 (exact-derived with shifted corroboration),
        // FY2011 (derived-only with ambiguous multi-provision intermediate filing excluded).
        AddColumn(
            bankB,
            "0000900002-10-000001",
            DocumentType.TenK,
            "2010-11-16",
            "2008-10-01",
            "2009-09-30",
            2009,
            SecFiscalPeriod.FullYear,
            (nii, 373_147),
            (nonii, 19_009),
            (gross, 691_774),
            (ie, 318_627),
            (after, 180_147),
            (prov, 193_000),
            (cost, 107_060),
            (pretax, 75_742),
            (property, -16_354)
        );
        AddColumn(
            bankB,
            "0000900002-10-000001",
            DocumentType.TenK,
            "2010-11-16",
            "2009-10-01",
            "2010-09-30",
            2010,
            SecFiscalPeriod.FullYear,
            (nii, 394_459),
            (nonii, 120_430),
            (gross, 663_560),
            (ie, 269_101),
            (after, 214_550),
            (prov, 179_909),
            (cost, 131_480),
            (pretax, 123_025),
            (property, -80_475)
        );
        AddColumn(
            bankB,
            "0000900002-11-000001",
            DocumentType.TenK,
            "2011-11-18",
            "2008-10-01",
            "2009-09-30",
            2009,
            SecFiscalPeriod.FullYear,
            (nii, 691_774),
            (nonii, 19_009),
            (ie, 318_627),
            (after, 180_147),
            (prov, 193_000),
            (cost, 107_060),
            (pretax, 75_742),
            (property, -16_354)
        );
        AddColumn(
            bankB,
            "0000900002-11-000001",
            DocumentType.TenK,
            "2011-11-18",
            "2009-10-01",
            "2010-09-30",
            2010,
            SecFiscalPeriod.FullYear,
            (nii, 663_560),
            (nonii, 120_430),
            (ie, 269_101),
            (after, 214_550),
            (prov, 179_909),
            (cost, 131_480),
            (pretax, 123_025),
            (property, -80_475)
        );
        AddColumn(
            bankB,
            "0000900002-11-000001",
            DocumentType.TenK,
            "2011-11-18",
            "2010-10-01",
            "2011-09-30",
            2011,
            SecFiscalPeriod.FullYear,
            (nii, 644_635),
            (nonii, 25_933),
            (ie, 227_696),
            (after, 323_835),
            (prov, 93_104),
            (cost, 136_059),
            (pretax, 173_659),
            (property, -40_050)
        );
        // 2012-11-21 10-K starts 2010 FY on 2009-09-30 (one day earlier than 2010-11-16 direct row)
        // and carries two distinct provisions on 2011 FY (excluded, must not derive).
        AddColumn(
            bankB,
            "0000900002-12-000001",
            DocumentType.TenK,
            "2012-11-21",
            "2009-09-30",
            "2010-09-30",
            2010,
            SecFiscalPeriod.FullYear,
            (nii, 663_560),
            (nonii, 120_430),
            (ie, 269_101),
            (after, 214_550),
            (prov, 179_909),
            (cost, 131_480),
            (pretax, 123_025),
            (property, -80_475)
        );
        AddColumn(
            bankB,
            "0000900002-12-000001",
            DocumentType.TenK,
            "2012-11-21",
            "2010-09-30",
            "2011-09-30",
            2011,
            SecFiscalPeriod.FullYear,
            (nii, 644_635),
            (nonii, 25_933),
            (ie, 227_696),
            (after, 323_835),
            (prov, 93_104),
            (prov2, 92_351),
            (cost, 136_059),
            (pretax, 173_659),
            (property, -40_050)
        );
        AddColumn(
            bankB,
            "0000900002-13-000001",
            DocumentType.TenK,
            "2013-11-26",
            "2010-09-30",
            "2011-09-30",
            2011,
            SecFiscalPeriod.FullYear,
            (nii, 644_635),
            (nonii, 25_933),
            (ie, 227_696),
            (after, 323_835),
            (prov, 93_104),
            (cost, 136_059),
            (pretax, 173_659),
            (property, -40_050)
        );

        await DbContext.SaveChangesAsync();
        return (bankA, bankB);
    }

    private async Task<EquityIssuer> SeedAnnualPartition(
        bool mixedFiscalStamps = false,
        bool reverse = false
    )
    {
        var bank = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKP",
            Name: "Regional Bank Partition",
            Cik: "0000900004"
        );
        DbContext.Set<EquityIssuer>().Add(bank);
        var rows = reverse ? AnnualBankInterestRows.Rows.Reverse() : AnnualBankInterestRows.Rows;
        foreach (var filing in rows.GroupBy(row => row.Filed))
        {
            var useFilingStamp = mixedFiscalStamps && filing.Key == AnnualBankInterestRows.NoteDate;
            var document = FactDocumentSeed.Filing(
                bank,
                filing.First().Form,
                "Quarterly financial data"
            );
            document.AccessionNumber = $"0000900004-{filing.Key.Replace("-", "")}";
            document.ReportingDate = DateOnly.Parse(filing.Key);
            document.ReportingForDate = DateOnly.Parse(
                filing.Key switch
                {
                    AnnualBankInterestRows.NoteDate => "2012-12-31",
                    "2012-05-10" => "2012-03-31",
                    _ => filing.Max(row => row.End)!,
                }
            );
            DbContext.Add(document);
            foreach (var row in filing)
            {
                Add("InterestIncomeExpenseNet", row.NetTag);
                Add("InterestExpense", row.Expense);
                Add("NoninterestIncome", row.Other);
                if (row.Gross is { } gross)
                    Add("InterestAndDividendIncomeOperating", gross);

                void Add(string tag, decimal thousands) =>
                    DbContext.Add(
                        new FinancialFact
                        {
                            EquityIssuerId = bank.Id,
                            FinancialConceptId = Concept(tag).Id,
                            DocumentId = document.Id,
                            Unit = "USD",
                            PeriodType = FactPeriodType.Duration,
                            PeriodStart = DateOnly.Parse(row.Start),
                            PeriodEnd = DateOnly.Parse(row.End),
                            Value = thousands * 1_000m,
                            FiscalYear = useFilingStamp ? 2012 : 2011,
                            FiscalPeriod = useFilingStamp ? SecFiscalPeriod.FullYear : row.Period,
                            Form = row.Form,
                            FiledDate = document.ReportingDate,
                            AccessionNumber = document.AccessionNumber,
                        }
                    );
            }
        }
        await DbContext.SaveChangesAsync();
        return bank;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compare_AnnualNoteUsesTheRequestedFiscalSlice(bool reverse)
    {
        var bank = await SeedAnnualPartition(mixedFiscalStamps: true, reverse: reverse);
        AddColumn(
            bank,
            "0000900004-20130225",
            DocumentType.TenK,
            "2013-02-25",
            "2012-01-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.FullYear,
            ("InterestIncomeExpenseNet", 140_000)
        );
        await DbContext.SaveChangesAsync();

        var q4 = await FactsSut().CompareFinancialFact(["BNKP"], "net-interest-income", 2012, "Q4");
        q4.Should().Contain("No company reported").And.NotContain("$34,067,000");
        var annual = await FactsSut()
            .CompareFinancialFact(["BNKP"], "net-interest-income", 2012, "FY");
        annual.Should().Contain("$140,000,000");

        AddColumn(
            bank,
            "0000900004-20130225",
            DocumentType.TenK,
            "2013-02-25",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.FullYear,
            ("InterestIncomeExpenseNet", 35_000)
        );
        await DbContext.SaveChangesAsync();
        var promoted = await FactsSut()
            .CompareFinancialFact(["BNKP"], "net-interest-income", 2012, "Q4");
        promoted.Should().Contain("$35,000,000").And.NotContain("$34,067,000");
    }

    [Fact]
    public async Task AnnualGrossInterestNote_LaterExpenseConflictRespectsKnownOn()
    {
        var bank = await SeedAnnualPartition();
        AddColumn(
            bank,
            "0000900004-20130226",
            DocumentType.EightK,
            "2013-02-26",
            "2011-10-01",
            "2011-12-31",
            2011,
            SecFiscalPeriod.Q4,
            ("InterestExpense", 6_193)
        );
        await DbContext.SaveChangesAsync();

        var before = await StatementSut()
            .GetFinancialStatement("BNKP", "income", 2011, "Q4", asOf: "2013-02-25");
        before.Should().Contain("| Net Interest Income | $34,067,000 | USD | Calculated |");
        var after = await StatementSut()
            .GetFinancialStatement("BNKP", "income", 2011, "Q4", asOf: "2013-02-26");
        after.Should().NotContain("| Net Interest Income |").And.NotContain("$34,067,000");
    }

    [Fact]
    public async Task AnnualGrossInterestNote_FactComparisonAndStatementsUseTheSameProof()
    {
        var bank = await SeedAnnualPartition();

        var facts = await FactsSut()
            .GetFinancialFact("BNKP", "net-interest-income", asOriginallyReported: true);
        facts
            .Should()
            .Contain(
                "| 2011-01-01 | 2011-03-31 | 2011 | Q1 | $34,872,000 | USD | 10-Q | 2012-05-10 |"
            )
            .And.Contain("$34,538,000")
            .And.Contain("$33,869,000")
            .And.Contain("$34,067,000 (calculated)")
            .And.Contain("$137,346,000")
            .And.Contain("less the first nine months")
            .And.NotContain("$40,259,000");
        var netConceptId = Concept("InterestIncomeExpenseNet").Id;
        var raw = await new FinancialFactRepository(DbContext)
            .GetConsolidatedByIssuerId(bank.Id)
            .Where(f =>
                f.FinancialConceptId == netConceptId && f.FiscalPeriod == SecFiscalPeriod.Q4
            )
            .Select(f => f.Value)
            .SingleAsync();
        raw.Should().Be(40_259_000m);
        var annualOnly = await FactsSut()
            .GetFinancialFact("BNKP", "net-interest-income", form: "10-K");
        annualOnly
            .Should()
            .Contain("$137,346,000")
            .And.NotContain("10-Q")
            .And.NotContain("$34,067,000")
            .And.NotContain("$40,259,000");

        var compared = await FactsSut()
            .CompareFinancialFact(["BNKP"], "net-interest-income", 2011, "Q4");
        compared
            .Should()
            .Contain("$34,067,000 (calculated)")
            .And.Contain("less the first nine months");
        var statement = await StatementSut()
            .GetFinancialStatement("BNKP", "income", 2011, "Q4", asOf: "2013-02-25");
        statement
            .Should()
            .Contain("| Net Interest Income | $34,067,000 | USD | Calculated |")
            .And.Contain("less the first nine months")
            .And.NotContain("| Revenue | $51,833,000");
        var beforeNote = await StatementSut()
            .GetFinancialStatement("BNKP", "income", 2011, "Q4", asOf: "2013-02-24");
        beforeNote.Should().NotContain("$40,259,000").And.NotContain("less the first nine months");
        var annualBeforeNote = await StatementSut()
            .GetFinancialStatement("BNKP", "income", 2011, "FY", asOf: "2013-02-24");
        annualBeforeNote
            .Should()
            .Contain(
                "| Net Interest Income | $137,346,000 | USD | Reported | 2011-01-01 | 2011-12-31 | 10-K | 2012-02-29 |"
            );
        var beforeQ1 = await StatementSut()
            .GetFinancialStatement("BNKP", "income", 2011, "Q1", asOf: "2012-05-09");
        beforeQ1.Should().NotContain("$34,872,000");
        var firstQ1 = await StatementSut()
            .GetFinancialStatement("BNKP", "income", 2011, "Q1", asOf: "2012-05-10");
        firstQ1.Should().Contain("| Net Interest Income | $34,872,000 | USD | Reported |");
        var revenue = await FactsSut().GetFinancialFact("BNKP", "revenue");
        revenue
            .Should()
            .Contain("$181,403,000")
            .And.NotContain("$51,833,000")
            .And.NotContain("$53,205,000")
            .And.NotContain("$52,953,000")
            .And.NotContain("$51,269,000");
        var tab = await TabSut()
            .LoadFinancialsTab(
                bank,
                FinancialStatementType.IncomeStatement,
                2011,
                SecFiscalPeriod.Q4
            );
        var net = tab.Lines.Single(row => row.Label == "Net Interest Income");
        net.Value.Should().Be(34_067_000m);
        net.CalculationNote.Should().Contain("less the first nine months");
    }

    [Fact]
    public async Task GetFinancialFact_EightRecordedPeriods_NormalizesDirectShiftedAndDerived()
    {
        await SeedEightPeriods();

        var bankAFacts = await FactsSut().GetFinancialFact("BNKA", "net-interest-income");
        var bankBFacts = await FactsSut().GetFinancialFact("BNKB", "net-interest-income");

        // 3 exact direct quarters for Bank A.
        bankAFacts
            .Should()
            .Contain(
                "| 2012-01-01 | 2012-03-31 | 2012 | Q1 | $33,321,000 | USD | 10-Q | 2013-05-01 |"
            )
            .And.Contain(
                "| 2012-04-01 | 2012-06-30 | 2012 | Q2 | $33,819,000 | USD | 10-Q | 2013-08-01 |"
            )
            .And.Contain(
                "| 2012-07-01 | 2012-09-30 | 2012 | Q3 | $33,795,000 | USD | 10-Q | 2013-10-31 |"
            );
        // 2 derived-only quarters for Bank A, dated from the 2014-02-21 full-proof filing.
        bankAFacts
            .Should()
            .Contain(
                "| 2012-10-01 | 2012-12-31 | 2012 | Q4 | $34,291,000 (calculated) | USD | 10-K | 2014-02-21 |"
            )
            .And.Contain(
                "| 2013-10-01 | 2013-12-31 | 2013 | Q4 | $35,654,000 (calculated) | USD | 10-K | 2014-02-21 |"
            );
        bankAFacts
            .Should()
            .NotContain("$39,140,000")
            .And.NotContain("$39,370,000")
            .And.NotContain("$38,820,000")
            .And.NotContain("$38,920,000")
            .And.NotContain("$38,779,000");

        // 1 exact direct year (FY2009), 1 exact-derived with shifted corroboration (FY2010),
        // 1 derived-only year (FY2011) for Bank B.
        bankBFacts
            .Should()
            .Contain(
                "| 2008-10-01 | 2009-09-30 | 2009 | FY | $373,147,000 | USD | 10-K | 2010-11-16 |"
            )
            .And.Contain(
                "| 2009-09-30 | 2010-09-30 | 2010 | FY | $394,459,000 (calculated) | USD | 10-K | 2012-11-21 |"
            )
            .And.Contain(
                "| 2010-09-30 | 2011-09-30 | 2011 | FY | $416,939,000 (calculated) | USD | 10-K | 2013-11-26 |"
            );
        bankBFacts
            .Should()
            .NotContain("$691,774,000")
            .And.NotContain("$663,560,000")
            .And.NotContain("$644,635,000");
    }

    [Fact]
    public async Task CompareFinancialFact_MistaggedNetInterest_ReturnsNormalizedFigures()
    {
        await SeedEightPeriods();

        var q1 = await FactsSut().CompareFinancialFact(["BNKA"], "net-interest-income", 2012, "Q1");
        var q4 = await FactsSut().CompareFinancialFact(["BNKA"], "net-interest-income", 2012, "Q4");
        var fy2010 = await FactsSut()
            .CompareFinancialFact(["BNKB"], "net-interest-income", 2010, "FY");

        q1.Should()
            .Contain(
                "| BNKA | Regional Bank Alpha | $33,321,000 | USD | 2012-03-31 | 10-Q | 2013-05-01 |"
            );
        q4.Should()
            .Contain(
                "| BNKA | Regional Bank Alpha | $34,291,000 (calculated) | USD | 2012-12-31 | 10-K | 2014-02-21 |"
            );
        fy2010
            .Should()
            .Contain(
                "| BNKB | Regional Bank Beta | $394,459,000 (calculated) | USD | 2010-09-30 | 10-K | 2012-11-21 |"
            );
    }

    [Fact]
    public async Task GetFinancialStatementAndWebTab_MistaggedNetInterest_NormalizeAndRespectAsOf()
    {
        var (bankA, bankB) = await SeedEightPeriods();

        var st2012Q1 = await StatementSut()
            .GetFinancialStatement("BNKA", "income", year: 2012, period: "Q1");
        var st2012Q4 = await StatementSut()
            .GetFinancialStatement("BNKA", "income", year: 2012, period: "Q4");
        var st2010Fy = await StatementSut()
            .GetFinancialStatement("BNKB", "income", year: 2010, period: "FY");
        var st2010FyAsOf2011 = await StatementSut()
            .GetFinancialStatement("BNKB", "income", year: 2010, period: "FY", asOf: "2011-12-01");
        var st2012Q4AsOf2013 = await StatementSut()
            .GetFinancialStatement("BNKA", "income", year: 2012, period: "Q4", asOf: "2013-02-25");

        st2012Q1.Should().Contain("| Net Interest Income | $33,321,000 | USD | Reported |");
        st2012Q4
            .Should()
            .Contain(
                "| Net Interest Income | $34,291,000 | USD | Calculated | 2012-10-01 | 2012-12-31 | 10-K | 2014-02-21 |"
            );
        st2010Fy
            .Should()
            .Contain(
                "| Net Interest Income | $394,459,000 | USD | Calculated | 2009-09-30 | 2010-09-30 | 10-K | 2012-11-21 |"
            );
        // As of 2011-12-01, the shifted 2012-11-21 filing does not exist; 2011-11-18 is dropped in favor
        // of the exact-span 2010-11-16 direct filing.
        st2010FyAsOf2011
            .Should()
            .Contain(
                "| Net Interest Income | $394,459,000 | USD | Reported | 2009-10-01 | 2010-09-30 | 10-K | 2010-11-16 |"
            );
        // As of 2013-02-25, the 2014-02-21 proof has not been filed yet, so no later proof leaks back.
        st2012Q4AsOf2013
            .Should()
            .Contain(
                "| Net Interest Income | $38,920,000 | USD | Reported | 2012-10-01 | 2012-12-31 | 10-K | 2013-02-25 |"
            );

        var tab2010 = await TabSut()
            .LoadFinancialsTab(
                bankB,
                FinancialStatementType.IncomeStatement,
                2010,
                SecFiscalPeriod.FullYear
            );
        var tabNii = tab2010.Lines.Single(l => l.Label == "Net Interest Income");
        tabNii.HasValue.Should().BeTrue();
        tabNii.Value.Should().Be(394_459_000m);
        tabNii.FiledDate.Should().Be(new DateOnly(2012, 11, 21));
        tabNii.Calculated.Should().BeTrue();
        tabNii.CalculationNote.Should().NotBeNullOrWhiteSpace();

        var tab2012Q1 = await TabSut()
            .LoadFinancialsTab(
                bankA,
                FinancialStatementType.IncomeStatement,
                2012,
                SecFiscalPeriod.Q1
            );
        var tabQ1Nii = tab2012Q1.Lines.Single(l => l.Label == "Net Interest Income");
        tabQ1Nii.HasValue.Should().BeTrue();
        tabQ1Nii.Value.Should().Be(33_321_000m);
        tabQ1Nii.FiledDate.Should().Be(new DateOnly(2013, 5, 1));
        tabQ1Nii.Calculated.Should().BeFalse();
    }

    [Fact]
    public async Task GetFinancialFact_AsOriginallyReportedAndMultiProvisionCutoff_PreserveSemantics()
    {
        var (_, bankB) = await SeedEightPeriods();
        // Add FY2012 with two multi-provision vetoed filings (2012-11-21, 2013-11-26) followed by
        // direct net on 2014-11-26.
        const string nii = "InterestIncomeExpenseNet";
        const string ie = "InterestExpense";
        const string after = "InterestIncomeExpenseAfterProvisionForLoanLoss";
        const string prov = "ProvisionForLoanAndLeaseLosses";
        const string prov2 = "ProvisionForLoanLeaseAndOtherLosses";
        AddColumn(
            bankB,
            "0000900002-12-000001",
            DocumentType.TenK,
            "2012-11-21",
            "2011-10-01",
            "2012-09-30",
            2012,
            SecFiscalPeriod.FullYear,
            (nii, 590_271),
            (ie, 193_249),
            (after, 352_067),
            (prov, 44_955),
            (prov2, 45_709)
        );
        AddColumn(
            bankB,
            "0000900002-13-000001",
            DocumentType.TenK,
            "2013-11-26",
            "2011-10-01",
            "2012-09-30",
            2012,
            SecFiscalPeriod.FullYear,
            (nii, 590_271),
            (ie, 193_249),
            (after, 352_067),
            (prov, 44_955),
            (prov2, 45_709)
        );
        AddColumn(
            bankB,
            "0000900002-14-000001",
            DocumentType.TenK,
            "2014-11-26",
            "2011-10-01",
            "2012-09-30",
            2012,
            SecFiscalPeriod.FullYear,
            (nii, 397_022),
            (ie, 193_249),
            (after, 352_067),
            (prov, 44_955)
        );
        await DbContext.SaveChangesAsync();

        // As-originally-reported for Bank A keeps 2012-05-10 direct for Q1 and 2014-02-21 derived for Q4
        // (never backdating Q4 to the 2013-02-25 repeat that lacks after-provision).
        var originalA = await FactsSut()
            .GetFinancialFact("BNKA", "net-interest-income", asOriginallyReported: true);
        originalA
            .Should()
            .Contain(
                "| 2012-01-01 | 2012-03-31 | 2012 | Q1 | $33,321,000 | USD | 10-Q | 2012-05-10 |"
            )
            .And.Contain(
                "| 2012-10-01 | 2012-12-31 | 2012 | Q4 | $34,291,000 (calculated) | USD | 10-K | 2014-02-21 |"
            )
            .And.NotContain("2013-02-25");

        // As-originally-reported for Bank B picks 2010-11-16 direct for FY2010 and 2011-11-18 derived for FY2011.
        var originalB = await FactsSut()
            .GetFinancialFact("BNKB", "net-interest-income", asOriginallyReported: true);
        originalB
            .Should()
            .Contain(
                "| 2009-10-01 | 2010-09-30 | 2010 | FY | $394,459,000 | USD | 10-K | 2010-11-16 |"
            )
            .And.Contain(
                "| 2010-10-01 | 2011-09-30 | 2011 | FY | $416,939,000 (calculated) | USD | 10-K | 2011-11-18 |"
            );

        // Multi-provision FY2012 as-of 2013-11-26 (before 2014-11-26 direct): excluded and withheld (omitted).
        var fy2012BeforeDirect = await StatementSut()
            .GetFinancialStatement("BNKB", "income", year: 2012, period: "FY", asOf: "2013-11-26");
        fy2012BeforeDirect
            .Should()
            .NotContain("Net Interest Income")
            .And.NotContain("$590,271,000");

        // Once 2014-11-26 direct arrives, FY2012 shows direct $397,022,000.
        var fy2012Latest = await StatementSut()
            .GetFinancialStatement("BNKB", "income", year: 2012, period: "FY");
        fy2012Latest.Should().Contain("| Net Interest Income | $397,022,000 | USD | Reported |");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task GetFinancialFact_NormalizedAnnualEvidencePlacesDerivedFourthQuarters(
        bool yearsFromReports,
        bool hasOwnReport,
        bool vetoedFourth
    )
    {
        await SeedNormalizedYearEvidence(
            yearsFromReports,
            hasOwnReport,
            vetoedFourth ? "unproved" : null
        );

        var history = await FactsSut().GetFinancialFact("NII", "net-interest-income");
        history
            .Should()
            .Contain(
                "| 2018-01-01 | 2018-12-31 | 2018 | FY | $130,000,000 | USD | 10-K | 2020-03-01 |"
            )
            .And.Contain("| 2018-07-01 | 2018-09-30 | 2019 | Q3 | $33,000,000 |")
            .And.NotContain("$39,370,000");
        if (hasOwnReport)
            history
                .Should()
                .Contain(
                    "| 2019-01-01 | 2019-12-31 | 2019 | FY | $135,276,000 (calculated) | USD | 10-K | 2020-03-01 |"
                );
        else
            history.Should().NotContain("| 2019 | FY |");
        if (!vetoedFourth && (!yearsFromReports || hasOwnReport))
            history
                .Should()
                .Contain("| 2018-10-01 | 2018-12-31 | 2018 | Q4 | $35,000,000 (derived) |");
        else
            history.Should().NotContain("| 2018 | Q4 |");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task GetFinancialFact_NormalizationKeepsTheFilingYearOfPromotedQuarters(
        bool yearsFromReports,
        bool hasOwnReport,
        bool hasLabelledFourth
    )
    {
        await SeedNormalizedYearEvidence(
            yearsFromReports,
            hasOwnReport,
            hasLabelledFourth ? "labelled" : "calculated"
        );

        foreach (var original in new[] { false, true })
        {
            foreach (var form in new[] { null, "10-K" })
            {
                var history = await FactsSut()
                    .GetFinancialFact(
                        "NII",
                        "net-interest-income",
                        form: form,
                        asOriginallyReported: original
                    );
                history
                    .Should()
                    .Contain("| 2018 | FY | $130,000,000 |")
                    .And.NotContain("$39,370,000");
                if (hasLabelledFourth)
                    history
                        .Should()
                        .Contain(
                            "| 2018-10-01 | 2018-12-31 | 2018 | Q4 | $35,000,000 | USD | 10-K | 2019-03-01 |"
                        );
                else if (!yearsFromReports || hasOwnReport)
                    history
                        .Should()
                        .Contain(
                            "| 2018-10-01 | 2018-12-31 | 2018 | Q4 | $33,819,000 (calculated) | USD | 10-K | 2020-03-01 |"
                        );
                else
                    history.Should().NotContain("| 2018 | Q4 |");
            }
        }
    }

    private async Task SeedNormalizedYearEvidence(
        bool yearsFromReports,
        bool hasOwnReport,
        string fourth
    )
    {
        var bank = EquityIssuerSeed.Create(Ticker: "NII", Name: "Regional Bank");
        bank.FiscalYearEndMonth = 12;
        bank.FiscalYearEndDay = 31;
        if (yearsFromReports)
            bank.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        bank.FiscalYearsFromReports.Should().Be(yearsFromReports);
        DbContext.Add(bank);

        const string nii = "InterestIncomeExpenseNet";
        const string ie = "InterestExpense";
        const string after = "InterestIncomeExpenseAfterProvisionForLoanLoss";
        const string provision = "ProvisionForLoanAndLeaseLosses";
        const string secondProvision = "ProvisionForLoanLeaseAndOtherLosses";
        const string later = "0000900001-20-000001";
        const string own = "0000900001-19-000001";
        AddColumn(
            bank,
            "0000900001-18-000001",
            DocumentType.TenQ,
            "2018-05-10",
            "2018-01-01",
            "2018-03-31",
            2018,
            SecFiscalPeriod.Q1,
            (nii, 30_000)
        );
        AddColumn(
            bank,
            "0000900001-18-000002",
            DocumentType.TenQ,
            "2018-08-10",
            "2018-04-01",
            "2018-06-30",
            2018,
            SecFiscalPeriod.Q2,
            (nii, 32_000)
        );
        AddColumn(
            bank,
            "0000900001-19-000002",
            DocumentType.TenQ,
            "2019-11-10",
            "2018-07-01",
            "2018-09-30",
            2019,
            SecFiscalPeriod.Q3,
            (nii, 33_000)
        );
        AddColumn(
            bank,
            later,
            DocumentType.TenK,
            "2020-03-01",
            "2018-01-01",
            "2018-12-31",
            2018,
            SecFiscalPeriod.FullYear,
            (nii, 130_000)
        );

        // The recorded gross-as-net column is unproved when the second provision disagrees.
        // Place it in the own report or the later report to exercise both directions of the guard.
        AddColumn(
            bank,
            hasOwnReport ? own : later,
            DocumentType.TenK,
            hasOwnReport ? "2019-03-01" : "2020-03-01",
            hasOwnReport ? "2018-01-01" : "2019-01-01",
            hasOwnReport ? "2018-12-31" : "2019-12-31",
            hasOwnReport ? 2018 : 2019,
            SecFiscalPeriod.FullYear,
            (nii, 39_370),
            (ie, 5_551),
            (after, 26_796),
            (provision, 7_023),
            (secondProvision, 7_500)
        );
        if (hasOwnReport)
            AddColumn(
                bank,
                later,
                DocumentType.TenK,
                "2020-03-01",
                "2019-01-01",
                "2019-12-31",
                2019,
                SecFiscalPeriod.FullYear,
                (nii, 157_480),
                (ie, 22_204),
                (after, 107_184),
                (provision, 28_092)
            );

        if (fourth == "labelled")
        {
            AddColumn(
                bank,
                own,
                DocumentType.TenK,
                "2019-03-01",
                "2018-10-01",
                "2018-12-31",
                2018,
                SecFiscalPeriod.Q4,
                (nii, 35_000)
            );
            AddColumn(
                bank,
                later,
                DocumentType.TenK,
                "2020-03-01",
                "2018-10-01",
                "2018-12-31",
                2019,
                SecFiscalPeriod.FullYear,
                (nii, 35_000)
            );
        }
        else if (fourth != null)
        {
            (string Tag, decimal Thousands)[] lines =
            [
                (nii, 39_370),
                (ie, 5_551),
                (after, 26_796),
                (provision, 7_023),
            ];
            AddColumn(
                bank,
                later,
                DocumentType.TenK,
                "2020-03-01",
                "2018-10-01",
                "2018-12-31",
                2019,
                SecFiscalPeriod.FullYear,
                fourth == "unproved" ? [.. lines, (secondProvision, 7_500)] : lines
            );
        }
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task RawRepositoryRead_MistaggedNetInterest_ReturnsUntouchedAsFiledValues()
    {
        var (bankA, bankB) = await SeedEightPeriods();

        // Raw repository reads still return the untouched as-filed 38,920,000 and 663,560,000 facts.
        var rawRepo = new FinancialFactRepository(DbContext);
        var niiConceptId = Concept("InterestIncomeExpenseNet").Id;
        var rawBankA = await rawRepo
            .GetConsolidatedByIssuerId(bankA.Id)
            .Where(f =>
                f.FinancialConceptId == niiConceptId
                && f.FiscalYear == 2012
                && f.FiscalPeriod == SecFiscalPeriod.Q4
            )
            .Select(f => f.Value)
            .ToListAsync();
        rawBankA.Should().Contain(38_920_000m);

        var rawBankB = await rawRepo
            .GetConsolidatedByIssuerId(bankB.Id)
            .Where(f =>
                f.FinancialConceptId == niiConceptId
                && f.FiscalYear == 2010
                && f.FiscalPeriod == SecFiscalPeriod.FullYear
            )
            .Select(f => f.Value)
            .ToListAsync();
        rawBankB.Should().Contain(663_560_000m);
    }

    [Fact]
    public async Task BankRevenueProtection_AndDimensionalFacts_RemainPreserved()
    {
        var (bankA, _) = await SeedEightPeriods();
        // Add a fee-only revenue tag on 2012 Q4 and a dimensional segment row to verify neither
        // bank revenue protection nor consolidated net interest normalization regress.
        AddFact(
            bankA,
            "RevenueFromContractWithCustomerExcludingAssessedTax",
            new DateOnly(2012, 10, 1),
            new DateOnly(2012, 12, 31),
            2012,
            SecFiscalPeriod.Q4,
            5_000_000m,
            "0000900001-14-000001",
            new DateOnly(2014, 2, 21),
            DocumentType.TenK
        );
        AddFact(
            bankA,
            "InterestExpense",
            new DateOnly(2012, 10, 1),
            new DateOnly(2012, 12, 31),
            2012,
            SecFiscalPeriod.Q4,
            999_000m,
            "0000900001-14-000001",
            new DateOnly(2014, 2, 21),
            DocumentType.TenK,
            dimensionsKey: "segment=consumer"
        );
        await DbContext.SaveChangesAsync();

        // Bank revenue protection is preserved: Bank A 2012 Q4 revenue is the closed BankSumProof
        // total (45,856,000 = 34,291,000 + 11,565,000), never the 5,000,000 fee slice or gross sum.
        var revenue = await FactsSut().GetFinancialFact("BNKA", "revenue");
        revenue
            .Should()
            .Contain(
                "| 2012-10-01 | 2012-12-31 | 2012 | Q4 | $45,856,000 | USD | 10-K | 2014-02-21 |"
            )
            .And.NotContain("$5,000,000")
            .And.NotContain("$50,485,000");

        // Bank A 2012 Q4 net interest still normalizes to 34,291,000 despite the dimensional segment row.
        var niiHistory = await FactsSut().GetFinancialFact("BNKA", "net-interest-income");
        niiHistory
            .Should()
            .Contain(
                "| 2012-10-01 | 2012-12-31 | 2012 | Q4 | $34,291,000 (calculated) | USD | 10-K | 2014-02-21 |"
            );
    }

    [Fact]
    public async Task CompareAndFactHistory_FourthQuarterPromotedViaRestamped_PreserveDerivedProvenance()
    {
        var bankC = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKC",
            Name: "Regional Bank Gamma",
            Cik: "0000900003"
        );
        DbContext.Set<EquityIssuer>().Add(bankC);
        const string nii = "InterestIncomeExpenseNet";
        const string ie = "InterestExpense";
        const string after = "InterestIncomeExpenseAfterProvisionForLoanLoss";
        const string prov = "ProvisionForLoanAndLeaseLosses";
        // Annual 2012 FY row anchors the year end (2012-12-31) for ReportedQuarterPromotion.
        AddColumn(
            bankC,
            "0000900003-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-01-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.FullYear,
            (nii, 135_226)
        );
        // Discrete Q4 (2012-10-01..2012-12-31) filed under fp=FY with mistagged gross-as-net, so
        // ReportedQuarterPromotion calls FinancialFact.Restamped(2012, Q4) on the derived copy.
        AddColumn(
            bankC,
            "0000900003-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.FullYear,
            (nii, 38_920),
            (ie, 4_629),
            (after, 30_076),
            (prov, 4_215)
        );
        await DbContext.SaveChangesAsync();

        var compared = await FactsSut()
            .CompareFinancialFact(["BNKC"], "net-interest-income", 2012, "Q4");
        compared
            .Should()
            .Contain(
                "| BNKC | Regional Bank Gamma | $34,291,000 (calculated) | USD | 2012-12-31 | 10-K | 2014-02-21 |"
            );

        var history = await FactsSut().GetFinancialFact("BNKC", "net-interest-income");
        history
            .Should()
            .Contain(
                "| 2012-10-01 | 2012-12-31 | 2012 | Q4 | $34,291,000 (calculated) | USD | 10-K | 2014-02-21 |"
            );
    }

    [Fact]
    public async Task GetFinancialFact_FormFilter_KeepsProvableFilingWhenOtherFormHasDirect()
    {
        // Reproduces Blocking Finding 1: 10-K filter keeps provable 10-K despite 10-Q direct, and
        // 10-Q filter keeps provable 10-Q despite 10-K direct.
        await SeedEightPeriods();
        var bankD = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKD",
            Name: "Regional Bank Delta",
            Cik: "0000900004"
        );
        DbContext.Set<EquityIssuer>().Add(bankD);
        AddColumn(
            bankD,
            "0000900004-12-000010",
            DocumentType.TenQ,
            "2012-05-10",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            ("InterestIncomeExpenseNet", 39_140),
            ("InterestExpense", 5_819),
            ("InterestIncomeExpenseAfterProvisionForLoanLoss", 24_049),
            ("ProvisionForLoanAndLeaseLosses", 9_272)
        );
        AddColumn(
            bankD,
            "0000900004-13-000001",
            DocumentType.TenK,
            "2013-02-25",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            ("InterestIncomeExpenseNet", 33_321)
        );
        await DbContext.SaveChangesAsync();

        var bankATenK = await FactsSut()
            .GetFinancialFact("BNKA", "net-interest-income", form: "10-K");
        bankATenK
            .Should()
            .Contain(
                "| 2012-01-01 | 2012-03-31 | 2012 | Q1 | $33,321,000 (calculated) | USD | 10-K | 2014-02-21 |"
            );

        var bankDTenQ = await FactsSut()
            .GetFinancialFact("BNKD", "net-interest-income", form: "10-Q");
        bankDTenQ
            .Should()
            .Contain(
                "| 2012-01-01 | 2012-03-31 | 2012 | Q1 | $33,321,000 (calculated) | USD | 10-Q | 2012-05-10 |"
            );
    }

    [Fact]
    public async Task GetFinancialFact_AsOriginallyReported_PreservesEarlierProvableDateBeforeLaterDirect()
    {
        // Reproduces Blocking Finding 2: earlier provable gross (2011-11-18) followed by later
        // matching direct (2013-11-26) returns 2011-11-18 (calculated) for original and 2013-11-26 direct for latest.
        var bankE = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKE",
            Name: "Regional Bank Epsilon",
            Cik: "0000900005"
        );
        DbContext.Set<EquityIssuer>().Add(bankE);
        AddColumn(
            bankE,
            "0000900005-11-000001",
            DocumentType.TenK,
            "2011-11-18",
            "2010-10-01",
            "2011-09-30",
            2011,
            SecFiscalPeriod.FullYear,
            ("InterestIncomeExpenseNet", 644_635),
            ("InterestExpense", 227_696),
            ("InterestIncomeExpenseAfterProvisionForLoanLoss", 323_835),
            ("ProvisionForLoanAndLeaseLosses", 93_104)
        );
        AddColumn(
            bankE,
            "0000900005-13-000001",
            DocumentType.TenK,
            "2013-11-26",
            "2010-10-01",
            "2011-09-30",
            2011,
            SecFiscalPeriod.FullYear,
            ("InterestIncomeExpenseNet", 416_939)
        );
        await DbContext.SaveChangesAsync();

        var original = await FactsSut()
            .GetFinancialFact("BNKE", "net-interest-income", asOriginallyReported: true);
        original
            .Should()
            .Contain(
                "| 2010-10-01 | 2011-09-30 | 2011 | FY | $416,939,000 (calculated) | USD | 10-K | 2011-11-18 |"
            );

        var latest = await FactsSut().GetFinancialFact("BNKE", "net-interest-income");
        latest
            .Should()
            .Contain(
                "| 2010-10-01 | 2011-09-30 | 2011 | FY | $416,939,000 | USD | 10-K | 2013-11-26 |"
            );
    }

    [Fact]
    public async Task AllReaders_DropForDirectTiedWithConflictingDirect_WithholdPeriod()
    {
        // Reproduces Blocking Finding 3 across GetFinancialFact, CompareFinancialFact,
        // GetFinancialStatement and StockTabService.
        var bankF = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKF",
            Name: "Regional Bank Zeta",
            Cik: "0000900006"
        );
        DbContext.Set<EquityIssuer>().Add(bankF);
        AddColumn(
            bankF,
            "0000900006-12-000010",
            DocumentType.TenQ,
            "2012-05-10",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            ("InterestIncomeExpenseNet", 80_000),
            ("NoninterestIncome", 10_000)
        );
        AddColumn(
            bankF,
            "0000900006-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            ("InterestIncomeExpenseNet", 100_000),
            ("InterestExpense", 20_000),
            ("InterestIncomeExpenseAfterProvisionForLoanLoss", 70_000),
            ("ProvisionForLoanAndLeaseLosses", 10_000),
            ("NoninterestIncome", 10_000)
        );
        AddColumn(
            bankF,
            "0000900006-14-000002",
            DocumentType.TenK,
            "2014-02-21",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            ("InterestIncomeExpenseNet", 79_000),
            ("NoninterestIncome", 10_000)
        );
        await DbContext.SaveChangesAsync();

        var factHistory = await FactsSut().GetFinancialFact("BNKF", "net-interest-income");
        factHistory.Should().NotContain("$79,000,000").And.NotContain("$80,000,000");

        var compared = await FactsSut()
            .CompareFinancialFact(["BNKF"], "net-interest-income", 2012, "Q1");
        compared.Should().NotContain("$79,000,000").And.NotContain("$80,000,000");

        var statement = await StatementSut()
            .GetFinancialStatement("BNKF", "income", year: 2012, period: "Q1");
        statement.Should().NotContain("Net Interest Income").And.NotContain("$79,000,000");

        var tab = await TabSut()
            .LoadFinancialsTab(
                bankF,
                FinancialStatementType.IncomeStatement,
                2012,
                SecFiscalPeriod.Q1
            );
        tab.Lines.Should().NotContain(l => l.Label == "Net Interest Income" && l.HasValue);
    }

    [Fact]
    public async Task MixedStatementAndWebTab_WithheldNetInterestQuarter_KeepDerivedRevenueAndNetIncome()
    {
        // Reproduces Blocking Finding 4: withholding a conflicted Q2 net-interest row must NOT remove
        // valid derived Q2 revenue or net income on GetFinancialStatement or StockTabService.
        var bankG = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKG",
            Name: "Regional Bank Eta",
            Cik: "0000900007"
        );
        DbContext.Set<EquityIssuer>().Add(bankG);
        // Q1 standalone figures.
        AddColumn(
            bankG,
            "0000900007-12-000010",
            DocumentType.TenQ,
            "2012-05-10",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            ("Revenues", 50_000),
            ("NetIncomeLoss", 12_000),
            ("InterestIncomeExpenseNet", 30_000)
        );
        // 6M cumulative figures for Revenue and Net Income (so Q2 is derived: 105k - 50k = 55k; 27k - 12k = 15k)
        // plus 6M NII (which would derive Q2 NII if not withheld), and a multi-provision withheld discrete Q2 NII.
        AddColumn(
            bankG,
            "0000900007-12-000020",
            DocumentType.TenQ,
            "2012-08-02",
            "2012-01-01",
            "2012-06-30",
            2012,
            SecFiscalPeriod.Q2,
            ("Revenues", 105_000),
            ("NetIncomeLoss", 27_000),
            ("InterestIncomeExpenseNet", 62_000)
        );
        AddColumn(
            bankG,
            "0000900007-12-000020",
            DocumentType.TenQ,
            "2012-08-02",
            "2012-04-01",
            "2012-06-30",
            2012,
            SecFiscalPeriod.Q2,
            ("InterestIncomeExpenseNet", 39_370),
            ("InterestExpense", 5_551),
            ("InterestIncomeExpenseAfterProvisionForLoanLoss", 26_796),
            ("ProvisionForLoanAndLeaseLosses", 7_023),
            ("ProvisionForLoanLeaseAndOtherLosses", 7_500)
        );
        await DbContext.SaveChangesAsync();

        var statement = await StatementSut()
            .GetFinancialStatement("BNKG", "income", year: 2012, period: "Q2");
        statement
            .Should()
            .Contain("| Revenue | $55,000,000 | USD | Derived quarter |")
            .And.Contain("| Net Income | $15,000,000 | USD | Derived quarter |")
            .And.NotContain("Net Interest Income");

        var tab = await TabSut()
            .LoadFinancialsTab(
                bankG,
                FinancialStatementType.IncomeStatement,
                2012,
                SecFiscalPeriod.Q2
            );
        tab.Lines.Single(l => l.Label == "Revenue").Value.Should().Be(55_000_000m);
        tab.Lines.Single(l => l.Label == "Net Income").Value.Should().Be(15_000_000m);
        tab.Lines.Should().NotContain(l => l.Label == "Net Interest Income" && l.HasValue);
    }

    [Fact]
    public async Task FactHistoryAndStatement_WithheldSecondHalf_DoesNotReappearAsFyMinusH1()
    {
        // Reproduces Blocking Finding 5 across both half-year creation sites (FinancialFactsTools
        // and FinancialStatementTools): a withheld H2 net-interest conflict must not be filled by FY - H1,
        // while unrelated Revenue on the same statement still derives H2.
        var bankH = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BNKH",
            Name: "Foreign Bank Theta",
            Cik: "0000900008"
        );
        DbContext.Set<EquityIssuer>().Add(bankH);
        // 6-K interim report establishes half-year reporting (H1 stamped Q2, comparative prior H1,
        // no quarterly profit).
        AddColumn(
            bankH,
            "0000900008-12-000010",
            DocumentType.SixK,
            "2012-08-15",
            "2011-01-01",
            "2011-06-30",
            2011,
            SecFiscalPeriod.Q2,
            ("Revenues", 95_000),
            ("InterestIncomeExpenseNet", 58_000)
        );
        AddColumn(
            bankH,
            "0000900008-12-000010",
            DocumentType.SixK,
            "2012-08-15",
            "2012-01-01",
            "2012-06-30",
            2012,
            SecFiscalPeriod.Q2,
            ("Revenues", 100_000),
            ("InterestIncomeExpenseNet", 60_000)
        );
        // 20-F annual report gives FY totals (FY - H1 would give Revenue H2 = 120m, NII H2 = 70m).
        AddColumn(
            bankH,
            "0000900008-13-000001",
            DocumentType.TwentyF,
            "2013-03-15",
            "2012-01-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.FullYear,
            ("Revenues", 220_000),
            ("InterestIncomeExpenseNet", 130_000)
        );
        // Multi-provision withheld H2 (2012-07-01..2012-12-31) for NII.
        AddColumn(
            bankH,
            "0000900008-13-000001",
            DocumentType.TwentyF,
            "2013-03-15",
            "2012-07-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.FullYear,
            ("InterestIncomeExpenseNet", 80_000),
            ("InterestExpense", 10_000),
            ("InterestIncomeExpenseAfterProvisionForLoanLoss", 55_000),
            ("ProvisionForLoanAndLeaseLosses", 15_000),
            ("ProvisionForLoanLeaseAndOtherLosses", 16_000)
        );
        await DbContext.SaveChangesAsync();

        var factHistory = await FactsSut().GetFinancialFact("BNKH", "net-interest-income");
        factHistory
            .Should()
            .Contain("| 2012-01-01 | 2012-12-31 | 2012 | FY | $130,000,000 |")
            .And.Contain("| 2012-01-01 | 2012-06-30 | 2012 | H1 | $60,000,000 |")
            .And.NotContain("| 2012 | H2 |")
            .And.NotContain("$70,000,000");

        var h2Statement = await StatementSut()
            .GetFinancialStatement("BNKH", "income", year: 2012, period: "H2");
        h2Statement
            .Should()
            .Contain("| Revenue | $120,000,000 | USD | Derived half-year |")
            .And.NotContain("Net Interest Income")
            .And.NotContain("$70,000,000");
    }
}
