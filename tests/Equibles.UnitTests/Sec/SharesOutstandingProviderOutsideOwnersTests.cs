using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using static Equibles.UnitTests.Sec.RecordedShareReport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The count of ESCO Technologies' 10-K of November 2026, whose cover page turned from the net count to the issued
/// shares, as every reader of the stored figures sees it.
/// </summary>
public class SharesOutstandingProviderOutsideOwnersTests
{
    private static readonly RecordedShareReport Annual = TenK("2026-11-30", "2026-09-30")
        .Cover(31_012_335)
        .Issued(30_968_909)
        .Own(5_056_771)
        .Average(25_892_000);

    private static readonly RecordedShareReport Quarterly = TenQ("2026-08-10", "2026-06-30")
        .Cover(25_907_567)
        .Issued(30_964_140)
        .Own(5_056_771)
        .Average(25_907_000);

    [Fact]
    public async Task GetCurrentSharesEvidence_CoverCountsTheOwnShares_StatesTheNetCountOfThatCover()
    {
        await using var db = NewDb();
        var stock = Seed(db, Annual, Quarterly);

        var evidence = await Provider(db).GetCurrentSharesEvidence(stock);

        evidence
            .Should()
            .Be(
                new CurrentSharesOutstanding(
                    25_955_564,
                    new DateOnly(2026, 11, 25),
                    new DateOnly(2026, 11, 30),
                    SharesOutstandingSourceKind.PeriodicCover
                )
                {
                    AccessionNumber = "2026-11-30",
                    Correction = new(
                        ShareCountCorrectionReason.OwnShares,
                        CoverShares: 31_012_335,
                        MovedShares: 5_056_771,
                        Shares: 25_955_564,
                        IssuedShares: 30_968_909,
                        BasicAverage: 25_892_000
                    ),
                }
            );
    }

    [Fact]
    public async Task Read_AsOfADayAfterThatCover_CountsTheSame()
    {
        await using var db = NewDb();
        var stock = Seed(db, Annual, Quarterly);
        var reader = new SharesOutstandingAsOfReader(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db)
        );

        (await reader.Read(new DateOnly(2026, 12, 31)))[stock.Id].Shares.Should().Be(25_955_564);
        (await reader.Read(new DateOnly(2026, 9, 30)))[stock.Id].Shares.Should().Be(25_907_567);
    }

    // The ownership page keeps its count while the version stands, so the proof has to change it.
    [Fact]
    public async Task ReadOwnershipInputsVersion_TheReportComesToProveTheCorrection_Changes()
    {
        await using var db = NewDb();
        var stock = Seed(db, TenK("2026-11-30", "2026-09-30").Cover(31_012_335), Quarterly);
        var before = await Provider(db).ReadOwnershipInputsVersion(stock, default);
        Seed(
            db,
            stock,
            TenK("2026-11-30", "2026-09-30").Issued(30_968_909).Own(5_056_771).Average(25_892_000)
        );

        (await Provider(db).ReadOwnershipInputsVersion(stock, default)).Should().NotBe(before);
    }

    private static EquityIssuer Seed(
        EquiblesFinancialDbContext db,
        params RecordedShareReport[] reports
    )
    {
        var stock = EquityIssuerSeed.Create(Ticker: "TEST", Name: "Test Issuer", Cik: "0000000077");
        db.Add(stock);
        Seed(db, stock, reports);
        return stock;
    }

    private static void Seed(
        EquiblesFinancialDbContext db,
        EquityIssuer stock,
        params RecordedShareReport[] reports
    )
    {
        foreach (var report in reports)
        {
            var document = new Document
            {
                EquityIssuerId = stock.Id,
                DocumentType = report.Report.Form,
                ReportingForDate = report.Sheet,
                ReportingDate = report.Report.FiledDate,
                AccessionNumber = $"{report.Report.FiledDate:yyyy-MM-dd}",
            };
            db.Add(document);
            foreach (var figure in report.Figures)
                db.Add(
                    new FinancialFact
                    {
                        EquityIssuerId = stock.Id,
                        FinancialConceptId = Concept(db, figure.Tag).Id,
                        Unit = figure.Unit,
                        PeriodType =
                            figure.PeriodStart == figure.PeriodEnd
                                ? FactPeriodType.Instant
                                : FactPeriodType.Duration,
                        PeriodStart = figure.PeriodStart,
                        PeriodEnd = figure.PeriodEnd,
                        Value = figure.Value,
                        FiscalYear = figure.PeriodEnd.Year,
                        FiscalPeriod = SecFiscalPeriod.Q3,
                        Form = report.Report.Form,
                        FiledDate = report.Report.FiledDate,
                        AccessionNumber = document.AccessionNumber,
                        Document = document,
                        DimensionsKey = FinancialDimensionSeed.Key(db, [.. figure.Pairs]),
                    }
                );
        }
        db.SaveChanges();
    }

    private static FinancialConcept Concept(EquiblesFinancialDbContext db, string tag)
    {
        var known = db
            .ChangeTracker.Entries<FinancialConcept>()
            .Select(entry => entry.Entity)
            .FirstOrDefault(concept => concept.Tag == tag);
        if (known != null)
            return known;
        var added = new FinancialConcept
        {
            Taxonomy = tag.StartsWith("Entity", StringComparison.Ordinal)
                ? FactTaxonomy.Dei
                : FactTaxonomy.UsGaap,
            Tag = tag,
        };
        db.Add(added);
        return added;
    }

    private static SharesOutstandingProvider Provider(EquiblesFinancialDbContext db) =>
        new(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

    private static EquiblesFinancialDbContext NewDb()
    {
        var context = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .EnableServiceProviderCaching(false)
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
        context.Database.EnsureCreated();
        return context;
    }
}
