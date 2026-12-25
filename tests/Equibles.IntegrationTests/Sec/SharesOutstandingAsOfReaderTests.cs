using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Sec;

// The per-class read correlates facts with their dimension set by key, which only real Postgres runs.
[Collection(ParadeDbCollection.Name)]
public class SharesOutstandingAsOfReaderTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string ClassAxis = "us-gaap:StatementClassOfStockAxis";
    private static readonly DateOnly AsOf = new(2026, 4, 20);

    private FinancialFact CoverCount(
        EquityIssuer issuer,
        FinancialConcept cover,
        decimal shares,
        params (string Axis, string Member)[] dimensions
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            FinancialConceptId = cover.Id,
            Unit = "shares",
            Value = shares,
            PeriodType = FactPeriodType.Instant,
            PeriodStart = AsOf,
            PeriodEnd = AsOf,
            FiscalYear = 2026,
            FiscalPeriod = SecFiscalPeriod.Q1,
            Form = DocumentType.TenQ,
            FiledDate = new DateOnly(2026, 4, 30),
            AccessionNumber = "0001326801-26-000040",
            DimensionsKey = FinancialDimensionSeed.Key(DbContext, dimensions),
        };

    [Fact]
    public async Task Read_PerClassCounts_SumsEachClassAndSkipsNonClassAndMultiAxisFacts()
    {
        var issuer = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "META");
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
            Label = "Entity Common Stock, Shares Outstanding",
        };
        DbContext.AddRange(issuer, cover);
        await DbContext.SaveChangesAsync();
        DbContext.AddRange(
            CoverCount(issuer, cover, 2_180m, (ClassAxis, "us-gaap:CommonClassAMember")),
            CoverCount(issuer, cover, 340m, (ClassAxis, "us-gaap:CommonClassBMember")),
            // A class member cut by a second axis is not a per-class cover count.
            CoverCount(
                issuer,
                cover,
                9_000m,
                (ClassAxis, "us-gaap:CommonClassAMember"),
                ("dei:LegalEntityAxis", "meta:SubsidiaryMember")
            )
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var counts = await new SharesOutstandingAsOfReader(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new StockSplitRepository(DbContext)
        ).Read(AsOf.AddDays(30));

        counts[issuer.Id]
            .Should()
            .Be(new SharesOutstandingAsOf(2_520, AsOf, IsClassSum: true, IsForeignForm: false));
    }

    // Ares and Stifel: the preferred stock and the notes each cover page counts are what its own
    // report calls them, on another axis or under no class at all.
    [Fact]
    public async Task Read_ClassesTheReportProvesAreNotCommon_AreLeftOut()
    {
        const string preferred = "ares:SeriesBMandatoryConvertiblePreferredStockMember";
        const string notes = "sf:SeniorNotes520Due2047Member";
        var ares = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "ARES");
        var stifel = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "SF");
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        var preferredCount = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "PreferredStockSharesOutstanding",
        };
        var debt = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "DebtInstrumentCarryingAmount",
        };
        DbContext.AddRange(ares, stifel, cover, preferredCount, debt);
        await DbContext.SaveChangesAsync();
        DbContext.AddRange(
            CoverCount(ares, cover, 224_138_030m, (ClassAxis, "us-gaap:CommonClassAMember")),
            CoverCount(ares, cover, 102_689_992m, (ClassAxis, "us-gaap:CommonClassCMember")),
            CoverCount(ares, cover, 30_000_000m, (ClassAxis, preferred)),
            CoverCount(ares, preferredCount, 30_000_000m),
            CoverCount(stifel, cover, 149_236_808m, (ClassAxis, "us-gaap:CommonStockMember")),
            CoverCount(stifel, cover, 225_000_000m, (ClassAxis, notes)),
            CoverCount(stifel, debt, 225_000_000m, ("us-gaap:LongtermDebtTypeAxis", notes))
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var counts = await new SharesOutstandingAsOfReader(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new StockSplitRepository(DbContext)
        ).Read(AsOf.AddDays(30));

        counts[ares.Id].Shares.Should().Be(326_828_022);
        counts[stifel.Id].Shares.Should().Be(149_236_808);
        (
            await new SharesOutstandingProvider(
                new FinancialFactRepository(DbContext),
                new FinancialConceptRepository(DbContext),
                new StockSplitRepository(DbContext)
            ).GetCurrentSharesOutstanding(stifel)
        )
            .Should()
            .Be(149_236_808);
    }

    [Fact]
    public async Task OwnershipShareVersionTracksTheCountAndItsClassEvidenceForOneStock()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "META");
        var other = EquityIssuerSeed.Create(Ticker: "OTHR");
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        DbContext.AddRange(issuer, other, cover);
        var count = CoverCount(issuer, cover, 2_180m, (ClassAxis, "us-gaap:CommonClassAMember"));
        DbContext.Add(count);
        await DbContext.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new StockSplitRepository(DbContext)
        );
        var before = await provider.ReadOwnershipInputsVersion(issuer, CancellationToken.None);
        DbContext.Add(CoverCount(other, cover, 340m));
        await DbContext.SaveChangesAsync();
        (await provider.ReadOwnershipInputsVersion(issuer, CancellationToken.None))
            .Should()
            .Be(before);

        await DbContext
            .Set<FinancialDimensionSetMember>()
            .Where(member => member.DimensionSetKey == count.DimensionsKey)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(member => member.Axis, "dei:OtherAxis")
            );
        var changedClass = await provider.ReadOwnershipInputsVersion(
            issuer,
            CancellationToken.None
        );
        changedClass.Should().NotBe(before);

        count.Form = DocumentType.TwentyF;
        count.Value = 2_181m;
        await DbContext.SaveChangesAsync();
        (await provider.ReadOwnershipInputsVersion(issuer, CancellationToken.None))
            .Should()
            .NotBe(changedClass);
    }

    // Reading a filing that states no cover count stores none, yet from then on its balance sheet may give the count.
    [Fact]
    public async Task OwnershipShareVersionTracksWhetherTheFilingWasRead()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "ONDS");
        var sheet = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "CommonStockSharesOutstanding",
        };
        var filing = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = new Equibles.Media.Data.Models.File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.TenQ,
            ReportingDate = new DateOnly(2026, 4, 30),
            ReportingForDate = AsOf,
            AccessionNumber = "0001326801-26-000040",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlUncompressedSize = 5_000_000,
            XbrlFactsVersion = XbrlFilingRead.CoverCountVersion - 1,
        };
        DbContext.AddRange(issuer, sheet, filing);
        var count = CoverCount(issuer, sheet, 590_159_870m);
        count.DocumentId = filing.Id;
        DbContext.Add(count);
        await DbContext.SaveChangesAsync();
        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new StockSplitRepository(DbContext)
        );
        var before = await provider.ReadOwnershipInputsVersion(issuer, CancellationToken.None);

        filing.XbrlFactsVersion = XbrlFilingRead.CoverCountVersion;
        await DbContext.SaveChangesAsync();

        (await provider.ReadOwnershipInputsVersion(issuer, CancellationToken.None))
            .Should()
            .NotBe(before);
    }

    // JBS's 20-F states its classes in whole shares and its next 10-Q a thousand times over; the weighted
    // average that settles which is right is an input to the count, so it moves the fingerprint too.
    [Fact]
    public async Task OwnershipShareVersionTracksTheWeightedAverageThatProvesADoubtedCount()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "JBS");
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        var average = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "WeightedAverageShares",
        };
        DbContext.AddRange(issuer, cover, average);
        (string, string) ClassA = ("ifrs-full:ClassesOfShareCapitalAxis", "jbs:ClassAMember");
        (string, string) ClassB = ("ifrs-full:ClassesOfShareCapitalAxis", "jbs:ClassBMember");
        var weighted = CoverCount(issuer, average, 1_068_508_877m);
        FinancialFact[] annual =
        [
            CoverCount(issuer, cover, 773_666_610m, ClassA),
            CoverCount(issuer, cover, 294_842_267m, ClassB),
            weighted,
        ];
        FinancialFact[] quarter =
        [
            CoverCount(issuer, cover, 777_017_145_000m, ClassA),
            CoverCount(issuer, cover, 294_842_267_000m, ClassB),
        ];
        foreach (var fact in annual)
            Date(fact, new DateOnly(2025, 12, 31), new DateOnly(2026, 3, 25), "20-F");
        foreach (var fact in quarter)
            Date(fact, new DateOnly(2026, 9, 30), new DateOnly(2026, 11, 9), "10-Q");
        DbContext.AddRange(annual);
        DbContext.AddRange(quarter);
        await DbContext.SaveChangesAsync();

        SharesOutstandingProvider Provider() =>
            new(
                new FinancialFactRepository(DbContext),
                new FinancialConceptRepository(DbContext),
                new StockSplitRepository(DbContext)
            );
        (await Provider().GetCurrentSharesOutstanding(issuer)).Should().Be(1_071_859_412);
        var before = await Provider().ReadOwnershipInputsVersion(issuer, CancellationToken.None);

        weighted.Value = 2_137_017_754m;
        await DbContext.SaveChangesAsync();

        (await Provider().ReadOwnershipInputsVersion(issuer, CancellationToken.None))
            .Should()
            .NotBe(before);
    }

    private static void Date(FinancialFact fact, DateOnly asOf, DateOnly filed, string accession)
    {
        fact.PeriodStart = fact.PeriodEnd = asOf;
        fact.FiledDate = filed;
        fact.AccessionNumber = accession;
    }
}
