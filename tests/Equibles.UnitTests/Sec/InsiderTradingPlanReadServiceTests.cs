using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Stores the trading arrangements of filed 10-Qs (TestAssets/Sec/TradingArrangements) and settles
/// which filing speaks for a quarter when an amendment follows the original.
/// </summary>
public class InsiderTradingPlanReadServiceTests
{
    private const string WithEightPlans = "pltr-10q-0001321655-26-000048.htm";
    private const string WithNoPlans = "meta-10q-0001628280-26-066773.htm";
    private static readonly DateOnly Quarter = new(2026, 9, 30);

    private sealed class PlansModuleConfiguration : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder) => builder.Entity<InsiderTradingPlan>();
    }

    private sealed class FixtureFileManager : IFileManager
    {
        public Dictionary<File, string> Fixtures { get; } = [];

        public Task<byte[]> GetContent(File file) => throw new NotSupportedException();

        public Task<Stream> OpenRead(File file) =>
            Task.FromResult<Stream>(
                new MemoryStream(
                    GzipCompressor.Compress(
                        System.IO.File.ReadAllBytes(
                            Path.Combine("TestAssets", "Sec", "TradingArrangements", Fixtures[file])
                        )
                    ),
                    writable: false
                )
            );

        public Task<File> SaveFile(byte[] content, string fileName, bool protect = false) =>
            throw new NotSupportedException();

        public Task<File> SaveInternalFile(
            byte[] content,
            string name,
            string extension,
            string contentType,
            string tier = null
        ) => throw new NotSupportedException();

        public void DeleteFile(File file) => throw new NotSupportedException();
    }

    private readonly EquiblesFinancialDbContext _context = new(
        new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options,
        new IModuleConfiguration[]
        {
            new CommonStocksModuleConfiguration(),
            new MediaModuleConfiguration(),
            new PlansModuleConfiguration(),
        }
    );

    private readonly FixtureFileManager _files = new();
    private readonly EquityIssuer _issuer = new() { Name = "Palantir", Cik = "1321655" };

    private Document Report(string accession, DateOnly filedOn, string fixture)
    {
        var envelope = new File();
        _files.Fixtures[envelope] = fixture;
        return new Document
        {
            EquityIssuerId = _issuer.Id,
            Issuer = _issuer,
            DocumentType = DocumentType.TenQ,
            AccessionNumber = accession,
            ReportingDate = filedOn,
            ReportingForDate = Quarter,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = envelope,
        };
    }

    private async Task<List<InsiderTradingPlan>> Read(Document report)
    {
        var plans = new InsiderTradingPlanRepository(_context);
        await new InsiderTradingPlanReadService(_files, plans).Read(report, CancellationToken.None);
        await plans.SaveChanges();
        return await plans.GetAll().ToListAsync();
    }

    [Fact]
    public async Task Stores_one_row_for_each_arrangement_and_action()
    {
        var stored = await Read(
            Report("0001321655-26-000048", new DateOnly(2026, 11, 3), WithEightPlans)
        );

        stored.Should().HaveCount(8);
        stored
            .Should()
            .OnlyContain(p =>
                p.EquityIssuerId == _issuer.Id
                && p.AccessionNumber == "0001321655-26-000048"
                && p.FilingDate == new DateOnly(2026, 11, 3)
                && p.PeriodEnd == Quarter
                && p.IsRule10b5One
            );

        var terminated = stored
            .Where(p => p.Action == InsiderTradingPlanAction.Terminated)
            .Select(p => (p.InsiderName, p.TerminationDate))
            .ToList();
        terminated
            .Should()
            .BeEquivalentTo(
                new (string, DateOnly?)[]
                {
                    ("Shyam Sankar", new DateOnly(2026, 8, 6)),
                    ("David Glazer", new DateOnly(2026, 8, 14)),
                }
            );

        var karp = stored.Single(p => p.InsiderName == "Alexander Karp");
        karp.Action.Should().Be(InsiderTradingPlanAction.Adopted);
        karp.InsiderTitle.Should().Be("Chief Executive Officer");
        karp.AdoptionDate.Should().Be(new DateOnly(2026, 8, 27));
        karp.ExpirationDate.Should().Be(new DateOnly(2027, 6, 11));
        karp.Shares.Should().Be(7_080_177m);
        karp.Terms.Should().StartWith("On August 27, 2026, Alexander Karp");
    }

    [Fact]
    public async Task A_filing_without_a_stated_period_cannot_speak_for_a_quarter()
    {
        var report = Report("0001321655-26-000048", new DateOnly(2026, 11, 3), WithEightPlans);
        report.ReportingForDate = DateOnly.MinValue;

        var stored = await Read(report);

        stored.Should().BeEmpty();
        InsiderTradingPlanReadService.SelectDue(new[] { report }.AsQueryable()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_combined_reports_arrangements_stay_with_the_registrant_that_states_them()
    {
        _issuer.Cik = "1999999";

        var stored = await Read(
            Report("0001321655-26-000048", new DateOnly(2026, 11, 3), WithEightPlans)
        );

        stored.Should().BeEmpty();
    }

    [Fact]
    public async Task An_amendment_that_restates_the_quarter_speaks_for_it()
    {
        var original = Report("0001321655-26-000048", new DateOnly(2026, 11, 3), WithEightPlans);
        var amendment = Report("0001321655-26-000055", new DateOnly(2026, 11, 20), WithEightPlans);
        await Read(original);

        var afterAmendment = await Read(amendment);
        afterAmendment.Should().HaveCount(8);
        afterAmendment.Should().OnlyContain(p => p.AccessionNumber == "0001321655-26-000055");

        // A reader version bump re-reads the original after the amendment already stands.
        var afterRereadingOriginal = await Read(original);
        afterRereadingOriginal.Should().HaveCount(8);
        afterRereadingOriginal
            .Should()
            .OnlyContain(p => p.AccessionNumber == "0001321655-26-000055");
    }

    [Fact]
    public async Task An_amendment_without_the_disclosure_leaves_the_originals_rows()
    {
        await Read(Report("0001321655-26-000048", new DateOnly(2026, 11, 3), WithEightPlans));

        var stored = await Read(
            Report("0001321655-26-000055", new DateOnly(2026, 11, 20), WithNoPlans)
        );

        stored.Should().HaveCount(8);
        stored.Should().OnlyContain(p => p.AccessionNumber == "0001321655-26-000048");
    }
}
