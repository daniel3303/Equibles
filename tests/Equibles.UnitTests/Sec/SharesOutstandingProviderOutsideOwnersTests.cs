using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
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
        var reader = AsOfReader(db);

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

        var counts = await AsOfReader(db).Read(new DateOnly(2026, 12, 31));

        counts[stock.Id]
            .Should()
            .Be(new SharesOutstandingAsOf(98_464_807, new DateOnly(2026, 10, 30), true, false));
    }

    // The quarter after: the cover page still repeats the issued shares, and the report states no own shares.
    private static readonly RecordedShareReport WithoutTheProof = TenQ("2027-02-08", "2026-12-31")
        .Cover(31_020_000)
        .Issued(31_015_000);

    [Fact]
    public async Task GetCurrentSharesEvidence_NextReportProvesNothing_StatesNoCountAndSaysWhy()
    {
        await using var db = NewDb();
        var stock = Seed(db, WithoutTheProof, Annual, Quarterly);
        var provider = Provider(db);

        (await provider.GetCurrentSharesEvidence(stock))
            .Should()
            .Be(
                new CurrentSharesOutstanding(
                    0,
                    new DateOnly(2027, 2, 3),
                    new DateOnly(2027, 2, 8),
                    SharesOutstandingSourceKind.PeriodicCover
                )
                {
                    AccessionNumber = "2027-02-08",
                    Unproven = new(
                        ShareCountCorrectionReason.OwnShares,
                        CoverShares: 31_020_000,
                        MovedShares: 5_056_771,
                        ProvenAsOf: new DateOnly(2026, 11, 25)
                    ),
                }
            );
        (await provider.GetCurrentSharesOutstanding(stock)).Should().BeNull();
        (await provider.GetCorroboratedSharesOutstanding(stock)).Should().BeNull();
        (await provider.GetSharesEvidenceBeforeNewestReport(stock)).Shares.Should().Be(25_955_564);
    }

    [Fact]
    public async Task Read_AsOfADayWithoutAProof_LeavesTheCompanyOutUntilTheCountIsKnownAgain()
    {
        await using var db = NewDb();
        var stock = Seed(
            db,
            TenQ("2027-05-10", "2027-03-31").Cover(26_000_000),
            WithoutTheProof,
            Annual,
            Quarterly
        );
        var reader = AsOfReader(db);

        (await reader.Read(new DateOnly(2026, 12, 31)))[stock.Id].Shares.Should().Be(25_955_564);
        (await reader.Read(new DateOnly(2027, 3, 31))).Should().NotContainKey(stock.Id);
        (await reader.Read(new DateOnly(2027, 6, 30)))[stock.Id].Shares.Should().Be(26_000_000);
    }

    // A report whose cover page states no usable count, with a balance sheet that calls the issued shares outstanding.
    private static readonly DateOnly AfterThatReport = new(2027, 2, 9);

    private static RecordedShareReport WithoutACover =>
        TenQ("2027-02-08", "2026-12-31").Issued(31_015_000).Outstanding(31_015_000);

    [Fact]
    public async Task SheetInThePlaceOfTheCover_CountsTheOwnSharesToo_IsCorrectedAsTheCoverWouldBe()
    {
        await using var db = NewDb();
        var stock = Seed(db, WithoutACover.Own(5_056_771).Average(25_958_000), Annual, Quarterly);

        var evidence = await Provider(db, AfterThatReport).GetCurrentSharesEvidence(stock);

        evidence.Shares.Should().Be(25_958_229);
        evidence.AsOf.Should().Be(new DateOnly(2026, 12, 31));
        evidence.Source.Should().Be(SharesOutstandingSourceKind.BalanceSheetFallback);
        evidence.Correction.CoverShares.Should().Be(31_015_000);
        var reader = AsOfReader(db);
        (await reader.Read(new DateOnly(2027, 2, 7)))[stock.Id].Shares.Should().Be(25_955_564);
        (await reader.Read(new DateOnly(2027, 2, 8)))[stock.Id].Shares.Should().Be(25_958_229);
    }

    [Fact]
    public async Task SheetInThePlaceOfTheCover_NothingProvesIt_StatesNoCount()
    {
        await using var db = NewDb();
        var stock = Seed(db, WithoutACover, Annual, Quarterly);

        var evidence = await Provider(db, AfterThatReport).GetCurrentSharesEvidence(stock);

        evidence
            .Should()
            .Be(
                new CurrentSharesOutstanding(
                    0,
                    new DateOnly(2026, 12, 31),
                    new DateOnly(2027, 2, 8),
                    SharesOutstandingSourceKind.BalanceSheetFallback
                )
                {
                    AccessionNumber = "2027-02-08",
                    Unproven = new(
                        ShareCountCorrectionReason.OwnShares,
                        CoverShares: 31_015_000,
                        MovedShares: 5_056_771,
                        ProvenAsOf: new DateOnly(2026, 11, 25)
                    ),
                }
            );
        (await AsOfReader(db).Read(new DateOnly(2027, 3, 31))).Should().NotContainKey(stock.Id);
    }

    [Fact]
    public async Task SheetInThePlaceOfTheCover_LeavesTheOwnSharesOut_Counts()
    {
        await using var db = NewDb();
        var stock = Seed(
            db,
            TenQ("2027-02-08", "2026-12-31")
                .Issued(31_015_000)
                .Own(5_056_771)
                .Outstanding(25_958_229),
            TenK("2026-11-30", "2026-09-30")
                .Cover(25_955_564)
                .Issued(30_968_909)
                .Own(5_056_771)
                .Outstanding(25_912_138)
                .Average(25_892_000)
        );

        var evidence = await Provider(db, AfterThatReport).GetCurrentSharesEvidence(stock);

        evidence.Shares.Should().Be(25_958_229);
        evidence.Correction.Should().BeNull();
        (await AsOfReader(db).Read(new DateOnly(2027, 3, 31)))[stock.Id]
            .Should()
            .Be(new SharesOutstandingAsOf(25_958_229, new DateOnly(2026, 12, 31), false, false));
    }

    // A forward split of three for two lies between the last proof and the cover page.
    [Fact]
    public async Task GetCurrentSharesEvidence_SplitSinceTheProof_ReadsTheRecordedSplit()
    {
        await using var db = NewDb();
        var stock = Seed(db, TenQ("2027-02-08", "2026-12-31").Cover(46_520_000), Annual, Quarterly);
        db.Add(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                EffectiveDate = new DateOnly(2027, 1, 4),
                Numerator = 3,
                Denominator = 2,
            }
        );
        db.SaveChanges();

        (await Provider(db).GetCurrentSharesEvidence(stock))
            .Unproven.MovedShares.Should()
            .Be(7_585_156.5m);
    }

    [Fact]
    public async Task ReadOwnershipInputsVersion_AnEarlierReportComesToProveTheCount_Changes()
    {
        await using var db = NewDb();
        var stock = Seed(
            db,
            WithoutTheProof,
            TenK("2026-11-30", "2026-09-30").Cover(31_012_335),
            Quarterly
        );
        var before = await Provider(db).ReadOwnershipInputsVersion(stock, default);
        Seed(
            db,
            stock,
            TenK("2026-11-30", "2026-09-30").Issued(30_968_909).Own(5_056_771).Average(25_892_000)
        );

        (await Provider(db).ReadOwnershipInputsVersion(stock, default)).Should().NotBe(before);
        (await Provider(db).GetCurrentSharesEvidence(stock)).Unproven.Should().NotBeNull();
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

    // Pacific Gas & Electric holds a block of its parent PG&E's shares. The combined filing states that block under the
    // utility's own member, so it is stored as the utility's own shares, or under the owner axis. Its older reports, not
    // read again yet, still hold the parent's figures, which prove the parent's count wrong and never the utility's.
    [Theory]
    [InlineData(ListedSecurityType.CommonShares, true, true)]
    [InlineData(ListedSecurityType.CommonShares, false, true)]
    [InlineData(ListedSecurityType.CommonShares, true, false)]
    [InlineData(ListedSecurityType.Unknown, true, true)]
    public async Task CoRegistrantThatHoldsTheBlock_CountsItsOwnCommonOnlyUnderItsOwnTitle(
        ListedSecurityType title,
        bool asOwnShares,
        bool afterParentReports
    )
    {
        const long own = 264_374_809;
        const long block = 477_743_590;
        const string utility = "pcg:PacificGasElectricCoMember";
        var newest = TenQ("2026-07-23", "2026-06-30").Cover(own).Issued(own).Outstanding(own);
        await using var db = NewDb();
        var stock = EquityIssuerSeed.Create(
            Ticker: "PCG-PA",
            Name: "Pacific Gas & Electric Co",
            Cik: "0000075488",
            ListedSecurityType: title
        );
        stock.FilesAsCoRegistrant = true;
        db.Add(stock);
        Seed(db, stock, asOwnShares ? newest.Own(block) : newest.OwnedBy(utility, block));
        if (afterParentReports)
            Seed(
                db,
                stock,
                TenQ("2026-04-23", "2026-03-31")
                    .Cover(2_679_968_318)
                    .Outstanding(2_202_224_728)
                    .Average(2_199_000_000),
                TenK("2026-02-12", "2025-12-31")
                    .Cover(2_675_711_544)
                    .Outstanding(2_197_942_874)
                    .OwnedBy(utility, block)
                    .Average(2_197_000_000),
                TenQ("2025-10-23", "2025-09-30")
                    .Cover(2_675_700_000)
                    .Outstanding(2_197_930_000)
                    .Average(2_197_000_000)
            );
        SharesOutstandingProvider provider = new(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db),
            equityIssuerRepository: new EquityIssuerRepository(db)
        );
        long? expected = title == ListedSecurityType.CommonShares ? own : null;

        var evidence = await provider.GetCurrentSharesEvidence(stock);

        (evidence?.Shares).Should().Be(expected);
        (evidence?.Correction).Should().BeNull();
        (evidence?.Unproven).Should().BeNull();
        (await provider.GetCurrentSharesOutstanding(stock)).Should().Be(expected);
        (await provider.GetCorroboratedSharesOutstanding(stock)).Should().Be(expected);
        (await provider.GetNewlyCorrectedShares(stock, own)).Should().BeNull();
        if (expected == null)
            (await provider.GetSharesEvidenceBeforeNewestReport(stock)).Should().BeNull();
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
                XbrlFactsVersion = XbrlFilingRead.CoverCountVersion,
                XbrlUncompressedSize = 5_000_000,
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

    private static SharesOutstandingProvider Provider(
        EquiblesFinancialDbContext db,
        DateOnly? today = null
    ) =>
        new(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db),
            today is { } day ? new FixedDay(day) : null
        );

    private sealed class FixedDay(DateOnly day) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }

    private static SharesOutstandingAsOfReader AsOfReader(EquiblesFinancialDbContext db) =>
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
