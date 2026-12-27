using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Media.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>A company's filed revenue, its stored releases, the sweep over them and the two tools that read both.</summary>
public abstract class ReleaseStatedRevenueTestBase : ParadeDbMcpTestBase
{
    protected static readonly DateOnly ReleaseFiled = new(2024, 2, 29);

    protected FinancialConcept Revenues { get; } = Concept("Revenues");
    protected FinancialConcept Sales { get; } = Concept("SalesRevenueNet");

    protected ReleaseStatedRevenueTestBase(ParadeDbFixture fixture)
        : base(fixture) { }

    protected static FinancialConcept Concept(string tag) =>
        new()
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
            Balance = ConceptBalance.Credit,
        };

    protected async Task<int> LookUp(EquityIssuer stock)
    {
        DbContext.ChangeTracker.Clear();
        return await Service(DbContext).LookUp(stock.Id, CancellationToken.None);
    }

    protected static ReleaseStatedRevenueService Service(
        EquiblesFinancialDbContext db,
        IFileManager files = null
    ) =>
        new(
            new EquityIssuerRepository(db),
            new FinancialFactRepository(db),
            new StatementFactRepository(db),
            new FinancialConceptRepository(db),
            new DocumentRepository(db),
            new ReleaseStatedRevenueRepository(db),
            new RestatedRevenueCheckRepository(db),
            files ?? FileManagerTestFactory.Create(new FileRepository(db))
        );

    protected FinancialFactsTools Facts(
        bool optedIn,
        bool showsUnchecked = false,
        bool withStore = true
    ) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            asFirstFiledRevenueOptIn: optedIn
                ? new AsFirstFiledRevenueQuarterOptIn(showsUnchecked)
                : null,
            statedRevenueRepository: withStore
                ? new ReleaseStatedRevenueRepository(DbContext)
                : null,
            reportedStatementRepository: new ReportedFinancialStatementRepository(DbContext)
        );

    protected Task<string> Statement(
        string ticker,
        int year,
        bool optedIn,
        bool showsUnchecked = false,
        bool withStore = true
    ) =>
        new FinancialStatementTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            asFirstFiledRevenueOptIn: optedIn
                ? new AsFirstFiledRevenueQuarterOptIn(showsUnchecked)
                : null,
            statedRevenueRepository: withStore
                ? new ReleaseStatedRevenueRepository(DbContext)
                : null,
            reportedStatementRepository: new ReportedFinancialStatementRepository(DbContext)
        ).GetFinancialStatement(ticker, "income", year, "Q4");

    protected void AddFact(
        EquityIssuer stock,
        DateOnly start,
        DateOnly end,
        decimal thousands,
        SecFiscalPeriod period,
        DateOnly filed,
        int? fiscalYear = null,
        FinancialConcept concept = null,
        DocumentType form = null
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConcept = concept ?? Revenues,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = thousands * 1_000m,
                    FiscalYear = fiscalYear ?? end.Year,
                    FiscalPeriod = period,
                    Form =
                        form
                        ?? (
                            period == SecFiscalPeriod.FullYear
                                ? DocumentType.TenK
                                : DocumentType.TenQ
                        ),
                    FiledDate = filed,
                    AccessionNumber = $"{stock.Cik}-{filed:yyMMdd}",
                }
            );

    protected EquityIssuer AddCompany(string ticker, string name, string cik)
    {
        var stock = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: name,
            Cik: cik
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        return stock;
    }

    protected async Task<Document> SeedRelease(
        EquityIssuer stock,
        string text,
        DateOnly? filed = null
    )
    {
        var file = AddText(text);
        var document = new Document
        {
            EquityIssuerId = stock.Id,
            Content = file,
            ContentId = file.Id,
            DocumentType = DocumentType.EightK,
            ReportingDate = filed ?? ReleaseFiled,
            ReportingForDate = filed ?? ReleaseFiled,
            Items = "2.02,9.01",
            LineCount = text.Split('\n').Length,
        };
        DbContext.Set<Document>().Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    protected File AddText(string text)
    {
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes(text) };
        var file = new File
        {
            Name = "filing",
            Extension = "txt",
            ContentType = "text/plain",
            Size = content.Bytes.Length,
            FileContent = content,
        };
        content.FileId = file.Id;
        DbContext.Set<File>().Add(file);
        return file;
    }
}
