using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Tools;
using Equibles.InsiderTrading.Repositories;
using Equibles.Media.Data;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.UnitTests.Sec;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.UnitTests.Mcp;

public class InsiderTradingPlanToolsTests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var ctx = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .EnableServiceProviderCaching(false)
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new InsiderTradingModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private static InsiderTradingPlanTools Sut(EquiblesFinancialDbContext db) =>
        new(
            new InsiderTradingPlanRepository(db),
            new EquityIssuerRepository(db),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<InsiderTradingPlanTools>>(),
            new DocumentRepository(db)
        );

    private static async Task<EquiblesFinancialDbContext> SeededDb()
    {
        var db = NewDb();
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NVDA",
            Name: "NVIDIA Corp.",
            Cik: "0001045810"
        );
        db.Add(stock);
        db.Add(
            new InsiderTradingPlan
            {
                EquityIssuerId = stock.Id,
                AccessionNumber = "0001045810-26-000075",
                FilingDate = new DateOnly(2026, 8, 26),
                PeriodEnd = new DateOnly(2026, 7, 26),
                InsiderName = "Aarti Shah",
                InsiderTitle = "Director",
                Action = InsiderTradingPlanAction.Adopted,
                IsRule10b5One = true,
                AdoptionDate = new DateOnly(2026, 5, 22),
                ExpirationDate = new DateOnly(2027, 5, 29),
                DurationDays = 372,
                Shares = 6_500m,
                Terms = "A trading plan for the sale of up to 6,500 shares.",
            }
        );
        db.Add(
            new InsiderTradingPlan
            {
                EquityIssuerId = stock.Id,
                AccessionNumber = "0001045810-26-000101",
                FilingDate = new DateOnly(2026, 11, 18),
                PeriodEnd = new DateOnly(2026, 10, 25),
                InsiderName = "Melissa Lora",
                Action = InsiderTradingPlanAction.Terminated,
                IsRule10b5One = false,
                TerminationDate = new DateOnly(2026, 9, 11),
            }
        );
        await db.SaveChangesAsync();
        return db;
    }

    private static Document Filing(InsiderTradingPlan plan) =>
        new()
        {
            EquityIssuerId = plan.EquityIssuerId,
            AccessionNumber = plan.AccessionNumber,
            DocumentType = DocumentType.TenQ,
            LineCount = 1,
            Content = new File
            {
                FileContent = new FileContent { Bytes = "Trading plans"u8.ToArray() },
            },
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_accessions_cite_only_the_requested_issuers_filing_on_the_matching_row(
        bool fileSystem
    )
    {
        await using var db = await SeededDb();
        var plans = db.Set<InsiderTradingPlan>().Local.OrderBy(p => p.FilingDate).ToArray();
        var report = Filing(plans[0]);
        if (fileSystem)
        {
            report.Content = new File
            {
                StorageProvider = StorageProvider.FileSystem,
                RelativePath = "filings/plan.txt",
                Size = 13,
            };
        }
        var otherIssuer = Guid.NewGuid();
        var shared = Filing(plans[0]);
        shared.EquityIssuerId = otherIssuer;
        var wrongIssuerOnly = Filing(plans[1]);
        wrongIssuerOnly.EquityIssuerId = otherIssuer;
        db.AddRange(shared, report, wrongIssuerOnly);
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTradingPlans("NVDA");

        output
            .Should()
            .Contain("| Terms | documentId |")
            .And.Contain("Pass documentId to ReadDocumentLines or SearchDocument");
        var rows = output.Split('\n');
        rows.Single(row => row.Contains("Aarti Shah"))
            .TrimEnd()
            .Should()
            .EndWith($"| {report.Id} |");
        rows.Single(row => row.Contains("Melissa Lora")).TrimEnd().Should().EndWith("|  |");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Ambiguous_or_unreadable_filings_leave_the_plans_uncited(
        int lineCount,
        bool hasBytes
    )
    {
        await using var db = await SeededDb();
        var plans = db.Set<InsiderTradingPlan>().Local.OrderBy(p => p.FilingDate).ToArray();
        var unreadable = Filing(plans[1]);
        unreadable.LineCount = lineCount;
        if (!hasBytes)
            unreadable.Content.FileContent.Bytes = [];
        db.AddRange(Filing(plans[0]), Filing(plans[0]), unreadable);
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTradingPlans("NVDA");

        output.Should().Contain("Showing rows 1-2 of 2").And.NotContain("documentId");
    }

    [Fact]
    public async Task Lists_the_most_recently_filed_plan_first_and_dashes_what_the_report_left_untagged()
    {
        await using var db = await SeededDb();

        var output = await Sut(db).GetInsiderTradingPlans("NVDA");

        output.Should().Contain("Showing rows 1-2 of 2").And.NotContain("documentId");
        output
            .Should()
            .Contain(
                "| 2026-11-18 | 2026-10-25 | Melissa Lora | - | Terminated | Non-Rule 10b5-1 | - | 2026-09-11 | - | - | - | - |"
            );
        output
            .Should()
            .Contain(
                "| 2026-08-26 | 2026-07-26 | Aarti Shah | Director | Adopted | Rule 10b5-1 | 2026-05-22 | - | 2027-05-29 | 372 | 6,500 | A trading plan for the sale of up to 6,500 shares. |"
            );
        output
            .IndexOf("Melissa Lora", StringComparison.Ordinal)
            .Should()
            .BeLessThan(output.IndexOf("Aarti Shah", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_filing_date_range_narrows_the_rows()
    {
        await using var db = await SeededDb();

        var output = await Sut(db).GetInsiderTradingPlans("NVDA", toDate: "2026-09-30");

        output.Should().Contain("Showing rows 1-1 of 1");
        output.Should().Contain("Aarti Shah");
        output.Should().NotContain("Melissa Lora");
    }
}
