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
    private const string CommonStock = "us-gaap:CommonStockMember";
    private const string ClassA = "us-gaap:CommonClassAMember";
    private const string ClassB = "us-gaap:CommonClassBMember";
    private const string Preferred = "test:SeriesAPreferredStockMember";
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

    // Company Facts brings a report's sheet before the report itself is read, and a report the reader never saw, or
    // passed over for its size, may state a cover count nobody stored.
    [Theory]
    [InlineData(XbrlFilingRead.CoverCountVersion - 1, 5_000_000L)]
    [InlineData(XbrlFilingRead.CoverCountVersion, XbrlFilingRead.MaxParseableEnvelopeBytes + 1)]
    [InlineData(null, null)]
    public async Task AReportWhoseCoverWasNotRead_ReplacesNothing(int? version, long? size)
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 13), cover: 570_552_341, sheet: 529_838_610);
        filer.ReadAs(version, size);
        filer.Report(September, filed: new(2026, 11, 12), cover: null, sheet: 590_159_870);

        (await filer.Evidence()).Shares.Should().Be(570_552_341);
    }

    // BlackRock and Expedia state their covers by class and leave one class out of the sheet's single number.
    [Theory]
    [InlineData(154_996_807, 154_869_259, 7_606_927, 154_606_029, 154_423_421, 7_606_927)]
    [InlineData(114_473_000, 114_495_891, 5_523_452, 113_122_000, 113_050_852, 5_523_452)]
    public async Task ACoverByClass_IsNeverReplacedByASheetThatLeavesAClassOut(
        long juneSheet,
        long juneCommon,
        long juneOther,
        long sheet,
        long common,
        long other
    )
    {
        var filed = new DateOnly(2026, 11, 5);
        (string, long)[] cover = [(CommonStock, common), (ClassB, other)];

        // The import first: the sheet alone, then the cover once the filing is read.
        await using var imported = FilerWithJuneByClass();
        imported.ReadAs(version: 0);
        imported.Report(September, filed, cover: null, sheet);
        (await imported.Evidence()).Shares.Should().Be(juneCommon + juneOther);
        imported.ReadAs(XbrlFilingRead.CoverCountVersion);
        imported.ClassReport(September, filed, coverAsOf: new(2026, 10, 31), cover, sheet: []);
        (await imported.Evidence()).Shares.Should().Be(common + other);

        // The filing first: the cover, then the sheet the import adds.
        await using var read = FilerWithJuneByClass();
        read.ClassReport(September, filed, coverAsOf: new(2026, 10, 31), cover, sheet: []);
        (await read.Evidence()).Shares.Should().Be(common + other);
        read.Report(September, filed, cover: null, sheet);
        (await read.Evidence()).Shares.Should().Be(common + other);

        // Read, and its cover states nothing usable: the sheet still counts one class fewer.
        await using var silent = FilerWithJuneByClass();
        silent.Report(September, filed, cover: null, sheet);
        (await silent.Evidence()).Shares.Should().Be(juneCommon + juneOther);

        Filer FilerWithJuneByClass()
        {
            var filer = new Filer();
            var juneFiled = new DateOnly(2026, 8, 6);
            filer.ClassReport(
                June,
                juneFiled,
                coverAsOf: new(2026, 7, 31),
                cover: [(CommonStock, juneCommon), (ClassB, juneOther)],
                sheet: []
            );
            filer.Report(June, juneFiled, cover: null, juneSheet);
            return filer;
        }
    }

    // A cover whose classes stand at different days gives no total, but it was stated: the sheet does not stand in for it.
    [Fact]
    public async Task AReportWhoseCoverCountCannotBeSummed_ReplacesNothing()
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 6), cover: 334_651_000, sheet: 335_291_000);
        var filed = new DateOnly(2026, 11, 4);
        filer.ClassReport(September, filed, new(2026, 10, 30), [(ClassA, 301_258_000)], sheet: []);
        filer.ClassReport(September, filed, new(2026, 10, 15), [(ClassB, 30_064_000)], sheet: []);
        filer.Report(September, filed, cover: null, sheet: 331_322_000);

        (await filer.Evidence()).Shares.Should().Be(334_651_000);
    }

    // AppLovin's single sheet number holds both classes of its cover.
    [Fact]
    public async Task ASheetThatAgreesWithTheClassesOfItsCover_ReplacesTheirSum()
    {
        await using var filer = new Filer();
        filer.ClassReport(
            June,
            filed: new(2026, 8, 5),
            coverAsOf: new(2026, 7, 30),
            cover: [(ClassA, 304_443_000), (ClassB, 30_208_000)],
            sheet: []
        );
        filer.Report(June, filed: new(2026, 8, 5), cover: null, sheet: 335_291_000);
        filer.Report(September, filed: new(2026, 11, 4), cover: null, sheet: 331_322_000);

        (await filer.Evidence()).Shares.Should().Be(331_322_000);
    }

    // Shares issued between a sheet and its cover part them by more than a missing class could, yet none is missing.
    [Fact]
    public async Task ASheetOfTheVeryClassesOfTheCover_ReplacesTheirSum()
    {
        await using var filer = new Filer();
        filer.ClassReport(
            June,
            filed: new(2026, 8, 5),
            coverAsOf: new(2026, 7, 29),
            cover: [(ClassA, 227_375_179), (ClassB, 23_638_426)],
            sheet: [(ClassA, 221_182_306), (ClassB, 23_638_426)]
        );
        filer.ClassReport(
            September,
            filed: new(2026, 11, 9),
            coverAsOf: default,
            cover: [],
            sheet: [(ClassA, 228_238_382), (ClassB, 23_638_426)]
        );

        (await filer.Evidence()).Shares.Should().Be(228_238_382 + 23_638_426);
    }

    // The covers of Zeta, Kiniksa and GigaCloud list their classes and the total of them; only the cover's day is made
    // impossible here.
    [Theory]
    [InlineData(
        "us-gaap:CommonClassAMember 231820551, us-gaap:CommonClassBMember 23638426, "
            + "zeta:CommonClassAAndCommonClassBMember 255458977",
        "us-gaap:CommonClassAMember 228238382, us-gaap:CommonClassBMember 23638426",
        251_876_808
    )]
    [InlineData(
        "us-gaap:CommonClassAMember 48836965, us-gaap:CommonClassBMember 895158, knsa:CommonClassA1Member 12781964, "
            + "knsa:CommonClassB1Member 16057618, us-gaap:CommonStockMember 78571705",
        "us-gaap:CommonClassAMember 48748820, us-gaap:CommonClassBMember 895158, knsa:CommonClassA1Member 12781964, "
            + "knsa:CommonClassB1Member 16057618",
        78_483_560
    )]
    [InlineData(
        "us-gaap:CommonClassAMember 29167292, us-gaap:CommonClassBMember 6456732, us-gaap:CommonStockMember 35624024",
        "us-gaap:CommonClassAMember 29255152, us-gaap:CommonClassBMember 6456732",
        35_711_884
    )]
    // The same cover beside a sheet that tags Class A alone.
    [InlineData(
        "us-gaap:CommonClassAMember 29167292, us-gaap:CommonClassBMember 6456732, us-gaap:CommonStockMember 35624024",
        "us-gaap:CommonClassAMember 29255152",
        35_711_884
    )]
    public async Task ACoverThatListsItsTotalBesideItsClasses_CountsThemOnce(
        string cover,
        string sheet,
        long expected
    )
    {
        await using var filer = new Filer();
        filer.Report(June, filed: new(2026, 8, 6), cover: expected * 98 / 100, sheet: null);
        filer.ClassReport(
            September,
            filed: new(2026, 11, 9),
            coverAsOf: new(2026, 9, 2),
            Counts(cover),
            Counts(sheet)
        );

        (await filer.Evidence()).Shares.Should().Be(expected);

        static (string, long)[] Counts(string counts) =>
            counts
                .Split(", ")
                .Select(count => count.Split(' '))
                .Select(count => (count[0], long.Parse(count[1])))
                .ToArray();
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

    // The day is impossible again, and the cover lists preferred stock and a total beside its classes. The total holds
    // the preferred shares or not, and counts nothing either way.
    [Theory]
    [InlineData(35_624_024)]
    [InlineData(36_124_024)]
    public async Task ACoverThatListsPreferredStockAndATotal_CompletesTheSheetWithItsCommonClassesOnly(
        long total
    )
    {
        await using var filer = new Filer();
        var filed = new DateOnly(2026, 11, 9);
        filer.Report(June, filed: new(2026, 8, 6), cover: 35_000_000, sheet: null);
        filer.ClassReport(
            September,
            filed,
            coverAsOf: new(2026, 9, 2),
            cover:
            [
                (ClassA, 29_167_292),
                (ClassB, 6_456_732),
                (Preferred, 500_000),
                (CommonStock, total),
            ],
            sheet: [(ClassA, 29_255_152)]
        );
        filer.PreferredStockValue(September, filed, Preferred);

        (await filer.Evidence()).Shares.Should().Be(29_255_152 + 6_456_732);
    }

    [Fact]
    public async Task ACoverThatCountsOnlyPreferredStock_LeavesTheCommonCountToItsSheet()
    {
        await using var filer = new Filer();
        var filed = new DateOnly(2026, 11, 12);
        filer.Report(June, filed: new(2026, 8, 13), cover: 570_552_341, sheet: 529_838_610);
        filer.Report(September, filed, cover: null, sheet: 590_159_870);
        filer.ClassReport(
            September,
            filed,
            coverAsOf: new(2026, 11, 2),
            cover: [(Preferred, 500_000)],
            sheet: []
        );
        filer.PreferredStockValue(September, filed, Preferred);

        (await filer.Evidence()).Shares.Should().Be(590_159_870);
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

    // Reinsurance Group of America, 10-Q for March 2020: the line for the outstanding shares states the issued ones,
    // which three months before stood 16.5 million own shares above them.
    [Theory]
    [InlineData(79_137_758, 62_583_958)]
    // The same company had it retired its own shares: issued and outstanding are one number, and rightly so.
    [InlineData(61_646_343, 61_646_343)]
    public async Task ASheetThatCallsItsIssuedSharesOutstanding_ReplacesNoCoverThatLeftTheOwnOnesOut(
        long issued,
        long expected
    )
    {
        await using var filer = new Filer();
        DateOnly december = new(2025, 12, 31);
        DateOnly march = new(2026, 3, 31);
        filer.Report(december, filed: new(2026, 2, 27), cover: 62_583_958, sheet: 62_656_102);
        filer.Stated("CommonStockSharesIssued", december, filed: new(2026, 2, 27), 79_137_758);
        filer.Stated("TreasuryStockShares", december, filed: new(2026, 2, 27), 16_481_656);
        filer.Report(march, filed: new(2026, 5, 7), cover: null, sheet: issued);
        filer.Stated("CommonStockSharesIssued", march, filed: new(2026, 5, 7), issued);
        filer.Stated("TreasuryStockShares", march, filed: new(2026, 5, 7), 0);

        (await filer.Evidence()).Shares.Should().Be(expected);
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
        private readonly FinancialConcept _preferredValue = new()
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "PreferredStockValue",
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
            _db.AddRange(Issuer, _cover, _sheet, _preferredValue);
        }

        public EquityIssuer Issuer { get; } =
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "FILER",
                Cik: "0001646188",
                Name: "A filer"
            );

        private int? _version = XbrlFilingRead.CoverCountVersion;
        private long? _size = 5_000_000;

        private readonly Dictionary<DateOnly, Document> _documents = [];
        private readonly Dictionary<string, FinancialConcept> _others = [];

        // How far the reader got with the reports added from here on; without a version no document is stored.
        public void ReadAs(int? version, long? size = 5_000_000) =>
            (_version, _size) = (version, size);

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

        // Any other line of the report's sheet.
        public void Stated(string tag, DateOnly period, DateOnly filed, long shares)
        {
            if (!_others.TryGetValue(tag, out var concept))
                _db.Add(
                    _others[tag] = concept =
                        new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = tag }
                );
            Add(concept, period, filed, period, shares, null, []);
        }

        // The line of the report's sheet that proves the class to be preferred stock.
        public void PreferredStockValue(DateOnly period, DateOnly filed, string member) =>
            Add(
                _preferredValue,
                period,
                filed,
                period,
                1_000,
                null,
                [("us-gaap:StatementClassOfStockAxis", member)]
            );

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
                    Document = _version == null ? null : Filing(period, filed, form),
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

        private Document Filing(DateOnly period, DateOnly filed, DocumentType form)
        {
            if (!_documents.TryGetValue(filed, out var document))
                _documents[filed] = document = new Document
                {
                    EquityIssuerId = Issuer.Id,
                    DocumentType = form ?? DocumentType.TenQ,
                    ReportingForDate = period,
                    ReportingDate = filed,
                };
            document.XbrlFactsVersion = _version.Value;
            document.XbrlUncompressedSize = _size;
            return document;
        }
    }
}
