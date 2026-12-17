using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// Broadcom's year ended 2025-11-02: the income statement of its 10-K and the figures the filing
/// tags. The statement states amortization as 6,031M in cost of revenue and 2,031M in operating
/// expenses, and a note states their total, 8,062M.
/// </summary>
internal static class BroadcomAnnualReportSeed
{
    public static readonly DateOnly YearStart = new(2024, 11, 4);
    public static readonly DateOnly YearEnd = new(2025, 11, 2);
    private const string Accession = "0001730168-25-000121";
    private static readonly DateOnly Filed = new(2025, 12, 18);

    private static readonly (FactTaxonomy Taxonomy, string Tag, decimal Millions)[] Figures =
    [
        (FactTaxonomy.UsGaap, "RevenueFromContractWithCustomerExcludingAssessedTax", 63_887),
        (
            FactTaxonomy.Custom,
            "avgo:Amortizationofacquisitionrelatedintangibleassetscostofproductssold",
            6_031
        ),
        (FactTaxonomy.UsGaap, "CostOfRevenue", 20_593),
        (FactTaxonomy.UsGaap, "GrossProfit", 43_294),
        (FactTaxonomy.UsGaap, "ResearchAndDevelopmentExpense", 10_977),
        (FactTaxonomy.UsGaap, "SellingGeneralAndAdministrativeExpense", 4_211),
        (FactTaxonomy.UsGaap, "AmortizationOfIntangibleAssets", 8_062),
        (
            FactTaxonomy.Custom,
            "avgo:Amortizationofacquisitionrelatedintangibleassetsoperatingexpenses",
            2_031
        ),
        (FactTaxonomy.UsGaap, "RestructuringSettlementAndImpairmentProvisions", 591),
        (FactTaxonomy.UsGaap, "OperatingExpenses", 17_810),
        (FactTaxonomy.UsGaap, "OperatingIncomeLoss", 25_484),
    ];

    public static async Task<EquityIssuer> Add(DbContext dbContext)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AVGO",
            Name: "Broadcom",
            Cik: "0001730168",
            FiscalYearEndMonth: 11,
            FiscalYearEndDay: 2
        );
        dbContext.Set<EquityIssuer>().Add(issuer);
        foreach (var (taxonomy, tag, millions) in Figures)
        {
            var concept = new FinancialConcept
            {
                Id = Guid.NewGuid(),
                Taxonomy = taxonomy,
                Tag = tag,
                Label = tag,
            };
            dbContext.Set<FinancialConcept>().Add(concept);
            dbContext.Set<FinancialFact>().Add(Fact(issuer, concept.Id, millions, YearStart));
        }

        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes("10-K") };
        var file = new File
        {
            Name = "filing",
            Extension = "txt",
            ContentType = "text/plain",
            Size = content.Bytes.Length,
            FileContent = content,
        };
        content.FileId = file.Id;
        dbContext.Set<File>().Add(file);
        var report = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = file,
            ContentId = file.Id,
            DocumentType = DocumentType.TenK,
            AccessionNumber = Accession,
            ReportingDate = Filed,
            ReportingForDate = YearEnd,
            LineCount = 1,
        };
        dbContext.Set<Document>().Add(report);
        dbContext
            .Set<ReportedFinancialStatement>()
            .Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer.Id,
                    Document = report,
                    AccessionNumber = Accession,
                    Kind = ReportedStatementKind.Income,
                    RoleUri = "http://www.broadcom.com/role/ConsolidatedStatementsofOperations",
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    PrimaryPeriodEnd = YearEnd,
                    Form = DocumentType.TenK,
                    FiledDate = Filed,
                    Payload = await System.IO.File.ReadAllTextAsync(
                        Path.Combine(
                            AppContext.BaseDirectory,
                            "Sec",
                            "Fixtures",
                            $"reported-income-statement-broadcom-10k-{Accession}.json"
                        )
                    ),
                }
            );
        await dbContext.SaveChangesAsync();
        return issuer;
    }

    public static FinancialFact Fact(
        EquityIssuer issuer,
        Guid conceptId,
        decimal millions,
        DateOnly start
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            FinancialConceptId = conceptId,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = YearEnd,
            Value = millions * 1_000_000m,
            FiscalYear = 2025,
            FiscalPeriod = start == YearStart ? SecFiscalPeriod.FullYear : SecFiscalPeriod.Q4,
            Form = DocumentType.TenK,
            FiledDate = Filed,
            AccessionNumber = Accession,
        };
}
