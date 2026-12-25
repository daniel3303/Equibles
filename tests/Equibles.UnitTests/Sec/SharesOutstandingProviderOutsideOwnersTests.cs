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

    // Security National Financial's cover pages repeat the issued shares every quarter.
    [Theory]
    [InlineData(27_377_289, true)] // August's cover page as it stands
    [InlineData(26_038_589, false)] // the same without the own shares
    public async Task GetNewlyCorrectedShares_AnswersOnlyUntilTheStoredCountWasCorrectedTheSameWay(
        long stored,
        bool isNew
    )
    {
        const string classA = "us-gaap:CommonClassAMember";
        const string classC = "us-gaap:CommonClassCMember";
        await using var db = NewDb();
        var stock = Seed(
            db,
            TenQ("2026-11-09", "2026-09-30")
                .Cover(23_611_549, classA)
                .Cover(3_787_680, classC)
                .Issued(23_589_478, classA)
                .Issued(3_787_811, classC)
                .Own(1_199_042, classA)
                .Own(117_184, classC)
                .Average(26_058_994),
            TenQ("2026-08-10", "2026-06-30")
                .Cover(23_588_157, classA)
                .Cover(3_789_132, classC)
                .Issued(23_583_948, classA)
                .Issued(3_789_130, classC)
                .Own(1_221_516, classA)
                .Own(117_184, classC)
                .Average(26_040_005),
            TenQ("2026-05-11", "2026-03-31")
                .Cover(22_450_787, classA)
                .Cover(3_587_099, classC)
                .Issued(22_432_763, classA)
                .Issued(3_587_237, classC)
                .Own(1_137_578, classA)
                .Own(104_604, classC)
                .Average(24_818_596)
        );

        var corrected = await Provider(db).GetNewlyCorrectedShares(stock, stored);

        (corrected?.Shares).Should().Be(isNew ? 26_083_003L : (long?)null);
    }

    // Hamilton Insurance: a reader that takes a count for one class has to know that it is the total of three.
    [Fact]
    public async Task Read_CoverLeavesClassesOut_MarksTheCorrectedCountAsASumOfClasses()
    {
        await using var db = NewDb();
        var stock = Seed(
            db,
            TenQ("2026-11-04", "2026-09-30")
                .Cover(66_221_080)
                .Outstanding(17_320_078, "us-gaap:CommonClassAMember")
                .Outstanding(66_278_404, "us-gaap:CommonClassBMember")
                .Outstanding(14_923_649, "us-gaap:CommonClassCMember")
                .Average(98_826_000)
        );

        var counts = await new SharesOutstandingAsOfReader(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db)
        ).Read(new DateOnly(2026, 12, 31));

        counts[stock.Id]
            .Should()
            .Be(new SharesOutstandingAsOf(98_464_807, new DateOnly(2026, 10, 30), true, false));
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
