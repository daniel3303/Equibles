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

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Cover pages that count preferred stock, notes or warrants beside the common classes, each with the
/// figures its own report states about them. All are recorded from quarterly reports of November 2026.
/// </summary>
public class SharesOutstandingProviderNonCommonClassTests
{
    private const string ClassAxis = "us-gaap:StatementClassOfStockAxis";
    private const string EquityAxis = "us-gaap:StatementEquityComponentsAxis";
    private const string Common = "us-gaap:CommonStockMember";
    private const string ClassA = "us-gaap:CommonClassAMember";
    private const string ClassB = "us-gaap:CommonClassBMember";
    private static readonly DateOnly Filed = new(2026, 11, 4);
    private static readonly DateOnly AsOf = new(2026, 10, 30);
    private static readonly DateOnly PeriodEnd = new(2026, 9, 30);

    public sealed record Figure(
        string Tag,
        decimal Value,
        params (string Axis, string Member)[] On
    );

    public sealed record Case(
        string Name,
        (string Member, decimal Count)[] Cover,
        Figure[] Report,
        long Expected
    )
    {
        public override string ToString() => Name;
    }

    public static TheoryData<Case> LeftOut() =>
        [
            // Stifel: notes listed on the exchange, carried as long-term debt.
            new(
                "notes",
                [(Common, 149_236_808m), ("sf:SeniorNotes520Due2047Member", 225_000_000m)],
                [
                    new(
                        "DebtInstrumentCarryingAmount",
                        225_000_000m,
                        ("us-gaap:LongtermDebtTypeAxis", "sf:SeniorNotes520Due2047Member")
                    ),
                ],
                149_236_808
            ),
            // Ares: the sheet states the class under the cover page's own member.
            new(
                "preferred, counted on the sheet",
                [
                    (ClassA, 224_138_030m),
                    ("us-gaap:NonvotingCommonStockMember", 3_489_911m),
                    (ClassB, 1_000m),
                    ("us-gaap:CommonClassCMember", 102_689_992m),
                    ("ares:SeriesBMandatoryConvertiblePreferredStockMember", 30_000_000m),
                ],
                [
                    new(
                        "PreferredStockSharesOutstanding",
                        30_000_000m,
                        (ClassAxis, "ares:SeriesBMandatoryConvertiblePreferredStockMember")
                    ),
                    new(
                        "CommonStockSharesOutstanding",
                        102_689_992m,
                        (ClassAxis, "us-gaap:CommonClassCMember")
                    ),
                ],
                330_318_933
            ),
            // Black Stone Minerals: units under another member, in thousands.
            new(
                "preferred units, temporary equity in thousands",
                [
                    ("bsm:CommonUnitsMember", 212_861_806m),
                    ("bsm:PreferredUnitsMember", 14_711_219m),
                ],
                [
                    new(
                        "TemporaryEquitySharesOutstanding",
                        14_711_000m,
                        (
                            "us-gaap:LimitedPartnersCapitalAccountByClassAxis",
                            "bsm:SeriesBCumulativeConvertiblePreferredUnitsMember"
                        )
                    ),
                ],
                212_861_806
            ),
            // Pagaya and Fortress Biotech: the sheet's one line names no class.
            new(
                "temporary equity without a class",
                [
                    (ClassA, 72_739_104m),
                    (ClassB, 11_288_577m),
                    ("us-gaap:SeriesAPreferredStockMember", 2_027_147m),
                ],
                [new("TemporaryEquitySharesOutstanding", 2_027_147m)],
                84_027_681
            ),
            new(
                "preferred without a class",
                [
                    (Common, 33_742_297m),
                    ("fbio:SeriesCumulativeRedeemablePerpetualPreferredStockMember", 3_427_138m),
                ],
                [new("PreferredStockSharesOutstanding", 3_427_138m)],
                33_742_297
            ),
            // Bruker: two members for one class.
            new(
                "preferred under another member",
                [
                    (Common, 152_722_385m),
                    ("brkr:SeriesAMandatoryConvertiblePreferredStockMember", 2_760_000m),
                ],
                [
                    new(
                        "PreferredStockSharesOutstanding",
                        2_760_000m,
                        (ClassAxis, "brkr:MandatoryConvertiblePreferredStockMember")
                    ),
                ],
                152_722_385
            ),
            // Zevia: issued after the quarter, so only its terms are stated.
            new(
                "preferred terms alone",
                [
                    (ClassA, 72_180_311m),
                    (ClassB, 5_208_885m),
                    ("us-gaap:SeriesAPreferredStockMember", 15_000m),
                ],
                [
                    new(
                        "PreferredStockDividendRatePercentage",
                        0.06m,
                        (ClassAxis, "us-gaap:SeriesAPreferredStockMember"),
                        ("us-gaap:SubsequentEventTypeAxis", "us-gaap:SubsequentEventMember")
                    ),
                ],
                77_389_196
            ),
            // 4D Molecular Therapeutics and Annexon: pre-funded warrants.
            new(
                "warrants",
                [(Common, 56_379_402m), ("fdmt:PreFundedWarrantsMember", 16_004_945m)],
                [
                    new(
                        "ClassOfWarrantOrRightOutstanding",
                        16_004_945m,
                        ("us-gaap:ClassOfWarrantOrRightAxis", "fdmt:PreFundedWarrantsMember")
                    ),
                ],
                56_379_402
            ),
            new(
                "warrants whose number moved after the quarter",
                [(Common, 190_763_984m), ("annx:PrefundedWarrantMember", 14_745_093m)],
                [
                    new(
                        "ClassOfWarrantOrRightOutstanding",
                        14_865_799m,
                        (EquityAxis, "annx:PrefundedWarrantMember")
                    ),
                ],
                190_763_984
            ),
        ];

    public static TheoryData<Case> StillCounted() =>
        [
            // Viper: the class that only votes is common stock by the taxonomy's definition.
            new(
                "vote-only class",
                [(ClassA, 192_668_368m), (ClassB, 168_551_337m)],
                [],
                361_219_705
            ),
            // Alliance Entertainment: the warrant count is cut by the class the warrants buy.
            new(
                "a class some warrants buy",
                [(ClassA, 50_979_630m), ("aent:CommonClassEMember", 60_000_000m)],
                [
                    new(
                        "ClassOfWarrantOrRightOutstanding",
                        60_000_000m,
                        ("us-gaap:ClassOfWarrantOrRightAxis", "aent:ClassEWarrantsMember")
                    ),
                    new(
                        "ClassOfWarrantOrRightOutstanding",
                        60_000_000m,
                        (ClassAxis, "aent:CommonClassEMember")
                    ),
                ],
                110_979_630
            ),
            // Pathfinder: the non-voting stock was preferred stock of the same number a year before.
            new(
                "a number both preferred and common stock carry",
                [
                    ("pbhc:VotingCommonStockMember", 4_603_187m),
                    ("pbhc:SeriesANonVotingCommonStockMember", 1_380_283m),
                ],
                [
                    new("PreferredStockSharesOutstanding", 1_380_283m),
                    new(
                        "CommonStockSharesOutstanding",
                        1_380_283m,
                        (ClassAxis, "us-gaap:NonvotingCommonStockMember")
                    ),
                ],
                5_983_470
            ),
            // Chain Bridge: units share their number with the redeemable class inside them.
            new(
                "temporary equity of another class",
                [(ClassB, 5_750_000m), ("cbrgu:ShareUnitMember", 23_000_000m)],
                [
                    new(
                        "TemporaryEquitySharesOutstanding",
                        23_000_000m,
                        (ClassAxis, "cbrgu:CommonClassaSubjectToRedemptionMember")
                    ),
                ],
                28_750_000
            ),
            // A class the sheet lists as common stock stays one, whatever its preferences.
            new(
                "common stock with preferred terms",
                [(ClassA, 40_000_000m), ("test:SeriesOneMember", 10_000_000m)],
                [
                    new("CommonStockSharesIssued", 9_800_000m, (ClassAxis, "test:SeriesOneMember")),
                    new(
                        "PreferredStockDividendRatePercentage",
                        0.05m,
                        (ClassAxis, "test:SeriesOneMember")
                    ),
                ],
                50_000_000
            ),
            // The name alone proves nothing.
            new(
                "a preferred member the report says nothing about",
                [(ClassA, 40_000_000m), ("test:SeriesTwoPreferredStockMember", 10_000_000m)],
                [new("PreferredStockSharesOutstanding", 7_000_000m)],
                50_000_000
            ),
        ];

    [Theory]
    [MemberData(nameof(LeftOut))]
    public async Task GetCurrentSharesOutstanding_AClassTheReportProvesIsNotCommon_IsLeftOut(
        Case recorded
    ) => (await Count(recorded)).Should().Be(recorded.Expected);

    [Theory]
    [MemberData(nameof(StillCounted))]
    public async Task GetCurrentSharesOutstanding_AClassNothingProves_IsStillCounted(
        Case recorded
    ) => (await Count(recorded)).Should().Be(recorded.Expected);

    // Every cover page of the issuer is read by the same rule: were an older one still to count the
    // notes, the newest would look like a collapse beside it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the older report does not prove it itself
    public async Task GetCurrentSharesOutstanding_AnOlderReportCountsTheClassToo_KeepsTheNewestCount(
        bool olderProvesItToo
    )
    {
        await using var db = NewDb();
        var stock = Stock();
        db.Add(stock);
        const string notes = "sf:SeniorNotes520Due2047Member";
        var debt = new Figure(
            "DebtInstrumentCarryingAmount",
            225_000_000m,
            ("us-gaap:LongtermDebtTypeAxis", notes)
        );
        Report(db, stock, [(Common, 9_000_000m), (notes, 225_000_000m)], [debt], months: 0);
        Report(
            db,
            stock,
            [(Common, 9_100_000m), (notes, 225_000_000m)],
            olderProvesItToo ? [debt] : [],
            months: -3
        );
        await db.SaveChangesAsync();

        (await Provider(db).GetCurrentSharesOutstanding(stock)).Should().Be(9_000_000);
    }

    // A class left out must not hold the total back for being dated apart from the common ones.
    [Fact]
    public async Task GetCurrentSharesOutstanding_TheClassLeftOutIsDatedEarlier_CountsTheCommonOnes()
    {
        await using var db = NewDb();
        var stock = Stock();
        db.Add(stock);
        const string preferred = "test:SeriesAPreferredStockMember";
        Report(
            db,
            stock,
            [(ClassA, 40_000_000m), (ClassB, 2_000_000m)],
            [new("PreferredStockValue", 1_000m, (ClassAxis, preferred))],
            months: 0
        );
        Add(db, stock, Cover(db), 500_000m, 0, PeriodEnd, (ClassAxis, preferred));
        await db.SaveChangesAsync();

        (await Provider(db).GetCurrentSharesOutstanding(stock)).Should().Be(42_000_000);
    }

    // The ownership page keeps its count while the version stands, so new proof has to change it.
    [Fact]
    public async Task ReadOwnershipInputsVersion_TheReportComesToProveAClass_Changes()
    {
        await using var db = NewDb();
        var stock = Stock();
        db.Add(stock);
        const string preferred = "test:SeriesAPreferredStockMember";
        Report(db, stock, [(ClassA, 40_000_000m), (preferred, 500_000m)], [], months: 0);
        await db.SaveChangesAsync();
        var before = await Provider(db).ReadOwnershipInputsVersion(stock, default);
        Report(db, stock, [], [new("PreferredStockValue", 1_000m, (ClassAxis, preferred))], 0);
        await db.SaveChangesAsync();

        (await Provider(db).ReadOwnershipInputsVersion(stock, default)).Should().NotBe(before);
    }

    [Fact]
    public async Task ReadOwnershipInputsVersion_AnEarlierReportComesToProveTheClass_Changes()
    {
        await using var db = NewDb();
        var stock = Stock();
        db.Add(stock);
        const string preferred = "test:SeriesAPreferredStockMember";
        Report(db, stock, [(ClassA, 40_000_000m), (preferred, 500_000m)], [], months: -3);
        Report(db, stock, [(ClassA, 41_000_000m), (preferred, 500_000m)], [], months: 0);
        await db.SaveChangesAsync();
        var before = await Provider(db).ReadOwnershipInputsVersion(stock, default);
        Report(db, stock, [], [new("PreferredStockValue", 1_000m, (ClassAxis, preferred))], -3);
        await db.SaveChangesAsync();

        (await Provider(db).ReadOwnershipInputsVersion(stock, default)).Should().NotBe(before);
        (await Provider(db).GetCurrentSharesOutstanding(stock)).Should().Be(41_000_000);
    }

    // Alcoa: the annual report states the class as preferred stock, the quarterly one after it only on its cover page.
    [Theory]
    [InlineData(true, false, 258_902_338)]
    [InlineData(false, false, 262_944_327)]
    [InlineData(true, true, 262_944_327)] // the quarterly report itself states it as common stock
    public async Task GetCurrentSharesOutstanding_OnlyAnEarlierReportCanProveTheClass_IsLeftOutWhenItDoes(
        bool proven,
        bool statedAsCommon,
        long expected
    )
    {
        await using var db = NewDb();
        var stock = Stock();
        db.Add(stock);
        const string preferred = "aa:SeriesAConvertiblePreferredStockMember";
        Figure StatedAs(string tag) => new(tag, 4_041_989m, (ClassAxis, preferred));
        Report(
            db,
            stock,
            [(Common, 258_884_337m), (preferred, 4_041_989m)],
            proven ? [StatedAs("PreferredStockSharesOutstanding")] : [],
            months: -3
        );
        Report(
            db,
            stock,
            [(Common, 258_902_338m), (preferred, 4_041_989m)],
            statedAsCommon ? [StatedAs("CommonStockSharesOutstanding")] : [],
            months: 0
        );
        await db.SaveChangesAsync();
        var asOf = new SharesOutstandingAsOfReader(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        (await Provider(db).GetCurrentSharesOutstanding(stock)).Should().Be(expected);
        (await asOf.Read(new DateOnly(2026, 12, 31)))[stock.Id].Shares.Should().Be(expected);
    }

    private static async Task<long?> Count(Case recorded)
    {
        await using var db = NewDb();
        var stock = Stock();
        db.Add(stock);
        Report(db, stock, recorded.Cover, recorded.Report, months: 0);
        await db.SaveChangesAsync();
        return await Provider(db).GetCurrentSharesOutstanding(stock);
    }

    private static void Report(
        EquiblesFinancialDbContext db,
        EquityIssuer stock,
        (string Member, decimal Count)[] cover,
        Figure[] figures,
        int months
    )
    {
        foreach (var (member, count) in cover)
            Add(db, stock, Cover(db), count, months, AsOf, (ClassAxis, member));
        foreach (var figure in figures)
            Add(
                db,
                stock,
                Concept(db, FactTaxonomy.UsGaap, figure.Tag),
                figure.Value,
                months,
                PeriodEnd,
                figure.On
            );
    }

    private static void Add(
        EquiblesFinancialDbContext db,
        EquityIssuer stock,
        FinancialConcept concept,
        decimal value,
        int months,
        DateOnly date,
        params (string Axis, string Member)[] on
    ) =>
        db.Add(
            new FinancialFact
            {
                EquityIssuerId = stock.Id,
                FinancialConceptId = concept.Id,
                Unit = "shares",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = date.AddMonths(months),
                PeriodEnd = date.AddMonths(months),
                Value = value,
                FiscalYear = 2026,
                FiscalPeriod = SecFiscalPeriod.Q3,
                Form = DocumentType.TenQ,
                FiledDate = Filed.AddMonths(months),
                AccessionNumber = $"REPORT{months}",
                Document = Filing(db, stock, months),
                DimensionsKey = FinancialDimensionSeed.Key(db, on),
            }
        );

    private static Document Filing(EquiblesFinancialDbContext db, EquityIssuer stock, int months)
    {
        var accession = $"REPORT{months}";
        var known = db
            .ChangeTracker.Entries<Document>()
            .Select(entry => entry.Entity)
            .FirstOrDefault(document => document.AccessionNumber == accession);
        if (known != null)
            return known;
        var added = new Document
        {
            EquityIssuerId = stock.Id,
            DocumentType = DocumentType.TenQ,
            ReportingForDate = PeriodEnd.AddMonths(months),
            ReportingDate = Filed.AddMonths(months),
            AccessionNumber = accession,
        };
        db.Add(added);
        return added;
    }

    private static FinancialConcept Cover(EquiblesFinancialDbContext db) =>
        Concept(db, FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding");

    private static FinancialConcept Concept(
        EquiblesFinancialDbContext db,
        FactTaxonomy taxonomy,
        string tag
    )
    {
        var known = db
            .ChangeTracker.Entries<FinancialConcept>()
            .Select(entry => entry.Entity)
            .FirstOrDefault(concept => concept.Taxonomy == taxonomy && concept.Tag == tag);
        if (known != null)
            return known;
        var added = new FinancialConcept { Taxonomy = taxonomy, Tag = tag };
        db.Add(added);
        return added;
    }

    private static EquityIssuer Stock() =>
        EquityIssuerSeed.Create(Ticker: "TEST", Name: "Test Issuer", Cik: "0000000077");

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
