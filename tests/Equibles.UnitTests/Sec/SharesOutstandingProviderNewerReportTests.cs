using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Sec;

// A 10-Q/10-K newer than the latest usable cover-page count states no such count, or dates it outside its own filing
// window. Its balance sheet's count then replaces the older one, but only where the filings show that both count the
// same shares.
public class SharesOutstandingProviderNewerReportTests
{
    private const string ClassA = "us-gaap:CommonClassAMember";
    private const string ClassB = "us-gaap:CommonClassBMember";
    private static readonly DateOnly June = new(2026, 6, 30);
    private static readonly DateOnly September = new(2026, 9, 30);

    // Ondas: the 10-Q for September 2026 prints its cover count without tagging it, so nothing states it as data.
    [Fact]
    public async Task NewerReportWithoutACoverCount_TakesItsBalanceSheetCount()
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 13), cover: 570_552_341, sheet: 529_838_610);
        filer.Report(September, filed: new(2026, 11, 12), cover: null, sheet: 590_159_870);

        var evidence = await filer.Evidence();

        evidence.Shares.Should().Be(590_159_870);
        evidence.AsOf.Should().Be(September);
        evidence.Filed.Should().Be(new DateOnly(2026, 11, 12));
        evidence.Source.Should().Be(SharesOutstandingSourceKind.BalanceSheetFallback);
        evidence.SupersededPeriodicShares.Should().Be(570_552_341);
        (await filer.Provider().GetCorroboratedSharesOutstanding(filer.Issuer))
            .Should()
            .Be(590_159_870, "the count it replaces is the second statement of the same shares");
    }

    // Digital Realty's sheet rounds to thousands and still beats a count two quarters old.
    [Fact]
    public async Task ARoundedNewerSheet_BeatsAnOlderCoverCount()
    {
        await using var filer = new Filer();
        filer.Report(new(2026, 3, 31), new(2026, 5, 1), cover: 351_406_070, sheet: 348_924_000);
        filer.Report(June, filed: new(2026, 7, 31), cover: null, sheet: 370_010_000);
        filer.Report(September, filed: new(2026, 10, 30), cover: null, sheet: 374_888_000);

        (await filer.Evidence()).Shares.Should().Be(374_888_000);
    }

    [Fact]
    public async Task NewestReportWithItsOwnCoverCount_KeepsIt()
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 13), cover: 570_552_341, sheet: 529_838_610);
        filer.Report(September, filed: new(2026, 11, 12), cover: 591_442_459, sheet: 590_159_870);

        var evidence = await filer.Evidence();

        evidence.Shares.Should().Be(591_442_459);
        evidence.Source.Should().Be(SharesOutstandingSourceKind.PeriodicCover);
    }

    // Sonic Automotive's covers of 2026 carry a day of October 2025, and its sheets tag Class A alone.
    [Fact]
    public async Task ClassCountsWithAnImpossibleDay_CompleteTheNewerSheet()
    {
        await using var filer = new Filer();
        filer.ClassReport(
            new(2025, 9, 30),
            filed: new(2025, 10, 23),
            coverAsOf: new(2025, 10, 21),
            cover: [(ClassA, 22_143_309), (ClassB, 12_029_375)],
            sheet: [(ClassA, 22_143_309)]
        );
        filer.ClassReport(
            June,
            filed: new(2026, 7, 30),
            coverAsOf: new(2025, 10, 21),
            cover: [(ClassA, 19_585_427), (ClassB, 12_029_375)],
            sheet: [(ClassA, 19_579_455)]
        );

        var evidence = await filer.Evidence();

        evidence.Shares.Should().Be(19_579_455 + 12_029_375);
        evidence.AsOf.Should().Be(June, "the cover's own day is impossible and never used");
    }

    // A blank-check company's sheet leaves out the redeemable shares its cover counts.
    [Fact]
    public async Task ASheetThatContradictsItsOwnCover_ReplacesNothing()
    {
        await using var filer = new Filer();
        filer.ClassReport(
            June,
            filed: new(2026, 8, 13),
            coverAsOf: new(2026, 8, 13),
            cover: [(ClassA, 35_390_000), (ClassB, 8_625_000)],
            sheet: [(ClassA, 890_000), (ClassB, 8_625_000)]
        );
        filer.ClassReport(
            September,
            filed: new(2026, 11, 13),
            coverAsOf: new(2026, 11, 30),
            cover: [(ClassA, 35_390_000), (ClassB, 8_625_000)],
            sheet: [(ClassA, 890_000), (ClassB, 8_625_000)]
        );

        (await filer.Evidence()).Shares.Should().Be(44_015_000);
    }

    // PG&E's cover counts shares its utility holds and its sheet does not, so the two are not one measure.
    [Theory]
    [InlineData(2_680_110_496, 2_202_366_726L, 2_202_416_553)]
    // Optical Cable's sheet stands below its cover and does not move.
    [InlineData(8_842_024, 8_199_825L, 8_199_825)]
    // A sheet that counts issued shares, treasury stock included.
    [InlineData(100_000_000, 120_000_000L, 121_000_000)]
    // The newer sheet is typed in thousands.
    [InlineData(570_552_341, 569_838_610L, 590_160)]
    // Without a sheet in the count's own filing only a near-equal one is trusted.
    [InlineData(570_552_341, null, 690_159_870)]
    public async Task ASheetNotShownToCountTheSameShares_ReplacesNothing(
        long cover,
        long? itsSheet,
        long newerSheet
    )
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 13), cover, itsSheet);
        filer.Report(September, filed: new(2026, 11, 12), cover: null, sheet: newerSheet);

        (await filer.Evidence()).Shares.Should().Be(cover);
    }

    // The sheets of a combined filing state a subsidiary's shares beside the parent's under a legal-entity axis.
    [Fact]
    public async Task ACoRegistrantsSheetCount_ReplacesNothing()
    {
        await using var filer = new Filer();
        filer.Report(new(2026, 3, 31), new(2026, 4, 30), cover: 1_127_301_098, sheet: null);
        filer.Sheet(
            September,
            filed: new(2026, 11, 5),
            30_537_500,
            ("dei:LegalEntityAxis", "so:AlabamaPowerMember")
        );

        (await filer.Evidence()).Shares.Should().Be(1_127_301_098);
    }

    // An amendment reports its own period again, and a foreign interim report counts in another unit.
    [Theory]
    [InlineData("TenQa")]
    [InlineData("SixK")]
    public async Task AReportOfAnotherForm_ReplacesNothing(string form)
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 13), cover: 570_552_341, sheet: 569_838_610);
        filer.Report(
            September,
            filed: new(2026, 11, 12),
            cover: null,
            sheet: 590_159_870,
            DocumentType.FromValue(form)
        );

        (await filer.Evidence()).Shares.Should().Be(570_552_341);
    }

    // A late report's cover can count the shares after the next period closed.
    [Fact]
    public async Task ACoverCountDatedAfterTheNewerSheet_Stands()
    {
        await using var filer = new Filer();
        filer.Report(
            June,
            filed: new(2026, 10, 5),
            cover: 570_552_341,
            sheet: 569_838_610,
            coverAsOf: new(2026, 10, 2)
        );
        filer.Report(September, filed: new(2026, 11, 12), cover: null, sheet: 560_159_870);

        (await filer.Evidence()).Shares.Should().Be(570_552_341);
    }

    // A note on a later offering dates its count after the report's own period.
    [Fact]
    public async Task ACountOfALaterEventInTheReport_IsNotItsBalanceSheet()
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 13), cover: 570_552_341, sheet: 569_838_610);
        filer.Report(September, filed: new(2026, 11, 12), cover: null, sheet: 590_159_870);
        filer.Sheet(new(2026, 10, 20), filed: new(2026, 11, 12), 610_000_000);

        (await filer.Evidence()).Shares.Should().Be(590_159_870);
    }

    // India Globalization Capital's 1-for-10 of December 2026 came after its 10-Q for September.
    [Fact]
    public async Task ASplitAfterTheNewerReport_RestatesItsCount()
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 14), cover: 103_384_008, sheet: 102_417_178);
        filer.Report(September, filed: new(2026, 11, 6), cover: null, sheet: 114_350_306);
        filer.Split(new(2026, 12, 15), 1, 10);

        (await filer.Evidence()).Shares.Should().Be(11_435_031);
    }

    // A sheet filed after a split may state either basis, so the older cover count stays, restated.
    [Fact]
    public async Task ASplitBetweenTheSheetAndItsFiling_KeepsTheCoverCount()
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 14), cover: 103_384_008, sheet: 102_417_178);
        filer.Report(September, filed: new(2026, 11, 6), cover: null, sheet: 11_435_031);
        filer.Split(new(2026, 10, 15), 1, 10);

        (await filer.Evidence()).Shares.Should().Be(10_338_401);
    }

    private sealed class Filer : IAsyncDisposable
    {
        private readonly EquiblesFinancialDbContext _db;
        private readonly FinancialConcept _cover = new()
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        private readonly FinancialConcept _sheet = new()
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "CommonStockSharesOutstanding",
        };

        public Filer()
        {
            var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .EnableServiceProviderCaching(false)
                .Options;
            _db = new EquiblesFinancialDbContext(
                options,
                new IModuleConfiguration[]
                {
                    new CommonStocksModuleConfiguration(),
                    new FinancialFactsTestModuleConfiguration(),
                    new CorporateActionsModuleConfiguration(),
                }
            );
            _db.Database.EnsureCreated();
            _db.AddRange(Issuer, _cover, _sheet);
        }

        public EquityIssuer Issuer { get; } =
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "FILER",
                Cik: "0001646188",
                Name: "A filer"
            );

        public void Report(
            DateOnly period,
            DateOnly filed,
            long? cover,
            long? sheet,
            DocumentType form = null,
            DateOnly? coverAsOf = null
        )
        {
            if (cover != null)
                Add(_cover, period, filed, coverAsOf ?? filed, cover.Value, form, []);
            if (sheet != null)
                Add(_sheet, period, filed, period, sheet.Value, form, []);
        }

        public void ClassReport(
            DateOnly period,
            DateOnly filed,
            DateOnly coverAsOf,
            (string Member, long Shares)[] cover,
            (string Member, long Shares)[] sheet
        )
        {
            const string axis = "us-gaap:StatementClassOfStockAxis";
            foreach (var (member, shares) in cover)
                Add(_cover, period, filed, coverAsOf, shares, null, [(axis, member)]);
            foreach (var (member, shares) in sheet)
                Add(_sheet, period, filed, period, shares, null, [(axis, member)]);
        }

        public void Sheet(
            DateOnly asOf,
            DateOnly filed,
            long shares,
            params (string Axis, string Member)[] dimensions
        ) => Add(_sheet, September, filed, asOf, shares, null, dimensions);

        public void Split(DateOnly effective, decimal numerator, decimal denominator) =>
            _db.Add(
                new StockSplit
                {
                    EquityIssuerId = Issuer.Id,
                    PriceSeriesTicker = Issuer.Presentation.Listing.Ticker,
                    EffectiveDate = effective,
                    Numerator = numerator,
                    Denominator = denominator,
                }
            );

        public SharesOutstandingProvider Provider() =>
            new(
                new FinancialFactRepository(_db),
                new FinancialConceptRepository(_db),
                new StockSplitRepository(_db)
            );

        public async Task<CurrentSharesOutstanding> Evidence()
        {
            await _db.SaveChangesAsync();
            return await Provider().GetCurrentSharesEvidence(Issuer);
        }

        public ValueTask DisposeAsync() => _db.DisposeAsync();

        private void Add(
            FinancialConcept concept,
            DateOnly period,
            DateOnly filed,
            DateOnly asOf,
            decimal value,
            DocumentType form,
            (string Axis, string Member)[] dimensions
        ) =>
            _db.Add(
                new FinancialFact
                {
                    EquityIssuerId = Issuer.Id,
                    FinancialConceptId = concept.Id,
                    Document = new Document
                    {
                        EquityIssuerId = Issuer.Id,
                        DocumentType = form ?? DocumentType.TenQ,
                        ReportingForDate = period,
                        ReportingDate = filed,
                    },
                    Unit = "shares",
                    PeriodType = FactPeriodType.Instant,
                    PeriodStart = asOf,
                    PeriodEnd = asOf,
                    FiledDate = filed,
                    Form = form ?? DocumentType.TenQ,
                    AccessionNumber = filed.ToString("yyyyMMdd"),
                    DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(
                        _db,
                        dimensions
                    ),
                    Value = value,
                }
            );
    }
}
