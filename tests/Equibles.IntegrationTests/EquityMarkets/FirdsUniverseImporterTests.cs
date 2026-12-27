using System.IO.Compression;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.BusinessLogic.Firds;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Esma.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.EquityMarkets;

/// <summary>
/// Contract: the newest complete full set replaces the authority's universe (rows it no longer states
/// are retired, not deleted), later deltas are applied once each in publication order, an already
/// recorded file is never downloaded again, and the primary-venue share gate answers from the result.
/// A market's home shares are the live shares homed on its venues; Xetra also needs the issuer to have sought one.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public partial class FirdsUniverseImporterTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // Publication dates must stay inside the importer's initial index lookback.
    private static readonly DateOnly FirstFull = DateOnly
        .FromDateTime(DateTime.UtcNow)
        .AddDays(-10);
    private static readonly DateOnly SecondFull = FirstFull.AddDays(7);
    private static readonly DateOnly DeltaDate = FirstFull.AddDays(3);

    private static string Fixture(string name) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "EquityMarkets", "Firds", name)
        );

    private FirdsUniverseImporter Importer(
        FakeIndex index,
        NoteList notes = null,
        EquiblesFinancialDbContext context = null
    ) =>
        new(
            [index],
            notes == null ? [] : [notes],
            ServiceScopeSubstitute.Create(
                (
                    typeof(FirdsImportRunRepository),
                    new FirdsImportRunRepository(context ?? DbContext)
                ),
                (
                    typeof(FirdsInstrumentRecordRepository),
                    new FirdsInstrumentRecordRepository(context ?? DbContext)
                )
            ),
            NullLogger<FirdsUniverseImporter>()
        );

    // The runs that name a published file; the coverage marker names none.
    private IQueryable<FirdsImportRun> FileRuns() =>
        DbContext
            .Set<FirdsImportRun>()
            .AsNoTracking()
            .Where(run => !run.FileName.StartsWith(FirdsImportRunRepository.CoveragePrefix));

    private Task<List<FirdsInstrumentRecord>> Rows() =>
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AsNoTracking()
            .OrderBy(row => row.Isin)
            .ToListAsync();

    [Fact]
    public async Task FullSetThenDeltas_StoreEveryEquityLineOnceAndAnswerThePrimaryVenueGate()
    {
        var full = Fixture("FULINS_E_sample.xml");
        var index = new FakeIndex();
        index.AddFull(FirstFull, full, EmptyFull(full));
        index.AddDelta(DeltaDate, 1, 1, Fixture("DLTINS_sample.xml"));

        await Importer(index).Import(CancellationToken.None);

        var rows = await Rows();
        rows.Should()
            .HaveCount(
                10,
                "seven equity lines from the full set plus three delta records; the structured product and the bond are not equities"
            );
        rows.Should()
            .AllSatisfy(row =>
            {
                row.Authority.Should().Be(EsmaFirdsClient.AuthorityCode);
                row.RemovedAt.Should().BeNull();
                row.Cfi.Should().StartWith("E").And.NotMatch("EY*");
            });
        rows.Single(row => row.Isin == "DE0005558696").TerminationDate.Should().NotBeNull();
        rows.Single(row => row.Isin == "PTSLB0AM0010").IssuerRequested.Should().BeTrue();
        rows.Single(row => row.Isin == "FI0009800395").IssuerRequested.Should().BeFalse();
        var runs = await FileRuns().OrderBy(run => run.FileName).ToListAsync();
        runs.Select(run => (run.FileName, run.Kind, run.RowsRead, run.RowsStored))
            .Should()
            .Equal(
                ($"DLTINS_{DeltaDate:yyyyMMdd}_01of01.zip", FirdsFileKind.Delta, 4, 3),
                ($"FULINS_E_{FirstFull:yyyyMMdd}_01of02.zip", FirdsFileKind.Full, 8, 7),
                ($"FULINS_E_{FirstFull:yyyyMMdd}_02of02.zip", FirdsFileKind.Full, 0, 0)
            );
        runs.Should().AllSatisfy(run => run.Checksum.Should().Be(index.Checksum(run.FileName)));
        var records = new FirdsInstrumentRecordRepository(DbContext);
        var now = DateTime.UtcNow;
        var lisbon = EquityMarketCatalog.TryGet("euronext-lisbon");
        var paris = EquityMarketCatalog.TryGet("euronext-paris");
        (
            await records.GetLiveShare(
                "PTSLB0AM0010",
                lisbon.FirdsAuthority,
                lisbon.FirdsVenueCodes,
                now
            )
        )
            .Should()
            .NotBeNull();
        (
            await records.GetLiveShare(
                "FR0005691656",
                paris.FirdsAuthority,
                paris.FirdsVenueCodes,
                now
            )
        )
            .Should()
            .NotBeNull();
        (
            await records.GetLiveShare(
                "FR0005691656",
                lisbon.FirdsAuthority,
                lisbon.FirdsVenueCodes,
                now
            )
        )
            .Should()
            .BeNull("the line is filed on Paris, not on a Lisbon venue");
        (await records.GetLiveShare("FI0009800395", EsmaFirdsClient.AuthorityCode, ["AQEA"], now))
            .RelevantTradingVenue.Should()
            .Be("DHEL", "the line is live on Aquis while its most relevant venue is Helsinki");
        (await records.GetLiveShare("SE0030026894", EsmaFirdsClient.AuthorityCode, ["SSME"], now))
            .Should()
            .BeNull("the line terminated on 2026-09-11");
        (await records.GetLiveShare("CA00791L1067", EsmaFirdsClient.AuthorityCode, ["DUSB"], now))
            .Should()
            .BeNull("a depositary receipt is not a share");
        (await records.GetLiveShare("US7591EP8869", EsmaFirdsClient.AuthorityCode, ["FRAB"], now))
            .Should()
            .NotBeNull("a preference share is a traded share line");
        (await records.CountHomeShares(lisbon, now)).Should().Be(1);
        (await records.CountHomeShares(paris, now)).Should().Be(1);
        (
            await records.GetLiveShare(
                "FR0005691656",
                FcaFirdsClient.AuthorityCode,
                paris.FirdsVenueCodes,
                now
            )
        )
            .Should()
            .BeNull("the FCA register stores nothing for a Paris line");
        (await records.CountHomeShares(EquityMarketCatalog.TryGet("nasdaq-helsinki"), now))
            .Should()
            .Be(
                1,
                "Aquis-quoted Raisio has its home on Nasdaq Helsinki's Nordic@Mid segment DHEL, a catalogued home venue"
            );
        (await records.CountHomeShares(EquityMarketCatalog.TryGet("nasdaq-stockholm"), now))
            .Should()
            .Be(0, "no Stockholm line is in the fixture");
        (
            await new FirdsImportRunRepository(DbContext).GetLatestFullPublication(
                EsmaFirdsClient.AuthorityCode,
                'E'
            )
        )
            .Should()
            .Be(FirstFull);
    }

    [Fact]
    public async Task HomeShares_NeedAnIssuerRequestOnlyWhereTheMarketRequiresIt()
    {
        var observedAt = DateTime.UtcNow;
        FirdsInstrumentRecord Line(
            string isin,
            string mic,
            string relevantVenue,
            bool? requested
        ) =>
            new()
            {
                Authority = EsmaFirdsClient.AuthorityCode,
                Isin = isin,
                Mic = mic,
                IssuerRequested = requested,
                Cfi = "ESVUFR",
                RelevantCompetentAuthority = "DE",
                RelevantTradingVenue = relevantVenue,
                ObservedAt = observedAt,
            };
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AddRange(
                // A foreign share the German open markets included on their own; its one requested line is abroad.
                Line("US0378331005", "FRAB", "FRAB", false),
                Line("US0378331005", "MUNB", "FRAB", false),
                Line("US0378331005", "XETB", "FRAB", false),
                Line("US0378331005", "XGLO", "FRAB", true),
                Line("DE0007664005", "FRAA", "FRAA", true),
                Line("DE0007664005", "HANA", "FRAA", true),
                // The issuer requested Düsseldorf, not its relevant venue Stuttgart.
                Line("DE000A3ESL51", "STUA", "STUA", false),
                Line("DE000A3ESL51", "DUSA", "STUA", true),
                // Stored before issuer requests were read; counted until a full file restates it.
                Line("DE000A13SUL5", "MUNB", "MUNB", null)
            );
        // A terminated requested line and another register's requested line do not make Apple German.
        var terminated = Line("US0378331005", "FRAA", "FRAB", true);
        terminated.TerminationDate = observedAt.AddDays(-1);
        var otherRegister = Line("US0378331005", "XETA", "FRAB", true);
        otherRegister.Authority = FcaFirdsClient.AuthorityCode;
        DbContext.Set<FirdsInstrumentRecord>().AddRange(terminated, otherRegister);
        // Oslo reports its own main-board listings as not issuer-requested; a market without the rule still counts them.
        DbContext.Set<FirdsInstrumentRecord>().Add(Line("BMG9156K1018", "XOSL", "XOSL", false));
        await DbContext.SaveChangesAsync();
        var records = new FirdsInstrumentRecordRepository(DbContext);
        var xetra = EquityMarketCatalog.TryGet("xetra");

        (await records.CountHomeShares(xetra, observedAt)).Should().Be(3);

        await records.UpsertRange([Line("DE000A13SUL5", "MUNB", "MUNB", false)]);
        (await records.CountHomeShares(xetra, observedAt))
            .Should()
            .Be(2, "a restated line that denies an issuer request stops counting");
        (await records.CountHomeShares(EquityMarketCatalog.TryGet("euronext-oslo"), observedAt))
            .Should()
            .Be(1);
    }

    // FIRDS rows read on 2026-12-01: SpareBank 1 SMN's equity certificate on Oslo, in both registers, classed as other
    // equity. Oslo's own list holds 26 savings banks this way. The last two rows are not register rows: they are the
    // shapes that must never count for another market.
    [Fact]
    public async Task HomeShares_CountAnotherEquityClassOnlyOnTheMarketThatNamesItAsItsOwn()
    {
        var observedAt = DateTime.UtcNow;
        FirdsInstrumentRecord Line(
            string isin,
            string mic,
            string cfi,
            string country,
            string relevantVenue,
            string authority = EsmaFirdsClient.AuthorityCode
        ) =>
            new()
            {
                Authority = authority,
                Isin = isin,
                Mic = mic,
                IssuerRequested = true,
                Lei = "7V6Z97IO7R1SEAO84Q32",
                Cfi = cfi,
                RelevantCompetentAuthority = country,
                RelevantTradingVenue = relevantVenue,
                ObservedAt = observedAt,
            };
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AddRange(
                Line("NO0006390301", "XOSL", "EMXXXR", "NO", "XOSL"),
                Line("NO0006390301", "XOSL", "EMXXXR", "GB", "TRQM", FcaFirdsClient.AuthorityCode),
                Line("NO0010000001", "XOSL", "EMXXXR", "GB", "XLON", FcaFirdsClient.AuthorityCode),
                Line("NO0010000002", "XOSL", "EMXXXR", "FR", "XPAR")
            );
        await DbContext.SaveChangesAsync();
        var records = new FirdsInstrumentRecordRepository(DbContext);
        var oslo = EquityMarketCatalog.TryGet("euronext-oslo");

        var certificate = await records.GetLiveShare(
            "NO0006390301",
            oslo.FirdsAuthority,
            oslo.FirdsVenueCodes,
            observedAt
        );

        certificate.Should().NotBeNull();
        certificate.RelevantTradingVenue.Should().Be("XOSL");
        (await records.GetLiveShareLines("NO0006390301", observedAt))
            .Should()
            .ContainSingle(
                "the British register's line names a London venue, so it is not Oslo's own"
            )
            .Which.Authority.Should()
            .Be(EsmaFirdsClient.AuthorityCode);
        (await records.CountHomeShares(oslo, observedAt)).Should().Be(1);
        (await records.CountHomeShares(EquityMarketCatalog.TryGet("euronext-paris"), observedAt))
            .Should()
            .Be(0, "an Oslo line of the class whose relevant venue is Paris is nobody's share");
        (await records.CountHomeShares(EquityMarketCatalog.TryGet("lse"), observedAt))
            .Should()
            .Be(0, "London names no such class, and cannot list an Oslo line");
    }

    // Bruton's Oslo receipt as three venues file it (rows read 2026-12-02): Euronext Growth Oslo, its relevant venue,
    // names the company; the British register's own relevant venue for it names the firm that reported it. Only the
    // relevant venue's row in the asked register states the issuer the venue admitted.
    [Fact]
    public async Task RelevantVenueLines_AreTheRowsEachIsinsOwnRelevantVenueFilesInOneRegister()
    {
        const string bruton = "2138002THGIF5AGMVR57";
        const string omcTankers = "213800UN25ILPRUQVA75";
        var observedAt = DateTime.UtcNow;
        FirdsInstrumentRecord Line(
            string isin,
            string mic,
            string relevantVenue,
            string lei,
            string authority = EsmaFirdsClient.AuthorityCode,
            string cfi = "EDSXDR",
            DateTime? removedAt = null
        ) =>
            new()
            {
                Authority = authority,
                Isin = isin,
                Mic = mic,
                Lei = lei,
                Cfi = cfi,
                RelevantCompetentAuthority = "NO",
                RelevantTradingVenue = relevantVenue,
                ObservedAt = observedAt,
                RemovedAt = removedAt,
            };
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AddRange(
                Line("NO0013036814", "MERK", "MERK", bruton),
                Line("NO0013036814", "CEUX", "MERK", bruton),
                Line("NO0013036814", "SGMX", "SGMX", "N9FYJ29MC81JI74MJE92", "FCA"),
                Line("NO0013759159", "MERK", "MERK", omcTankers),
                Line("NO0013597419", "XOSL", "XOSL", "5493005YJTU769NW5I10"),
                Line("NO0012785098", "MERK", "MERK", bruton, removedAt: observedAt),
                Line("NO0010096985", "XOSL", "XOSL", bruton, cfi: "ESVUFR")
            );
        await DbContext.SaveChangesAsync();
        var records = new FirdsInstrumentRecordRepository(DbContext);
        var asOf = DateTime.UtcNow;

        var lines = await records.GetRelevantVenueLines(
            EsmaFirdsClient.AuthorityCode,
            ["NO0013036814", "NO0013759159", "NO0012785098", "NO0012751991"],
            asOf
        );
        var receipts = await records.GetReceiptIsins(bruton, asOf);

        lines
            .Select(line => (line.Isin, line.Mic, line.Lei))
            .Should()
            .BeEquivalentTo([
                ("NO0013036814", "MERK", bruton),
                ("NO0013759159", "MERK", omcTankers),
            ]);
        receipts.Should().Equal("NO0013036814");
    }

    // FIRDS rows read on 2026-12-02. Counted: ABN AMRO's certificates of shares on Amsterdam, a French regional bank's
    // cooperative certificate on Paris, Implantica's Swedish receipts on Stockholm's growth market, and The Kingfish
    // Company on Oslo, whose one ISIN ESMA's register classes as convertible and the British register as a share.
    // Refused: Robertet's investment certificate, since Robertet's share is listed in Paris, and Autoliv's Swedish
    // receipt, since Autoliv's share trades under its American ISIN. The last row is not a register row: a line that
    // names no issuer.
    [Fact]
    public async Task HomeShares_CountACertificateOrReceiptOnlyWhileTheRegisterListsNoShareOfItsIssuer()
    {
        var observedAt = DateTime.UtcNow;
        FirdsInstrumentRecord Line(
            string isin,
            string mic,
            string cfi,
            string lei,
            string country,
            string relevantVenue,
            string authority = EsmaFirdsClient.AuthorityCode
        ) =>
            new()
            {
                Authority = authority,
                Isin = isin,
                Mic = mic,
                IssuerRequested = true,
                Lei = lei,
                Cfi = cfi,
                RelevantCompetentAuthority = country,
                RelevantTradingVenue = relevantVenue,
                ObservedAt = observedAt,
            };
        const string robertet = "969500EUEC3HIYQOCS92";
        const string autoliv = "A23RUXWKASG834LTMK28";
        const string kingfish = "9845004WD3997B9F1061";
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AddRange(
                Line("NL0011540547", "XAMS", "EDSXDR", "BFXS5XCH7N0Y05NIXW11", "NL", "XAMS"),
                Line("FR0000044323", "XPAR", "EMXXXN", "969500VSI0Q11PB93327", "FR", "XPAR"),
                Line("SE0014855029", "MNSE", "EDSXDR", "5493007VLX358PSHF006", "SE", "MNSE"),
                Line("NL00150001S5", "MERK", "ECVUFB", kingfish, "NO", "MERK"),
                Line(
                    "NL00150001S5",
                    "MERK",
                    "ESVUFR",
                    kingfish,
                    "GB",
                    "BLOX",
                    FcaFirdsClient.AuthorityCode
                ),
                Line("FR0000045601", "XPAR", "EMXXXN", robertet, "FR", "XPAR"),
                Line("FR0000039091", "XPAR", "ESVUFN", robertet, "FR", "XPAR"),
                Line("SE0021309614", "XSTO", "EDSXDR", autoliv, "SE", "XSTO"),
                Line("US0528001094", "FRAB", "ESVUFR", autoliv, "DE", "MUNB"),
                Line("NL0010000003", "XAMS", "EDSXDR", null, "NL", "XAMS")
            );
        await DbContext.SaveChangesAsync();
        var records = new FirdsInstrumentRecordRepository(DbContext);
        Task<List<string>> Home(string market) =>
            records
                .GetHomeShareIsins(EquityMarketCatalog.TryGet(market), observedAt)
                .OrderBy(isin => isin)
                .ToListAsync();

        (await Home("euronext-amsterdam")).Should().Equal("NL0011540547");
        (await Home("euronext-paris"))
            .Should()
            .Equal(["FR0000039091", "FR0000044323"], "Robertet is listed by its share");
        (await Home("nasdaq-stockholm"))
            .Should()
            .Equal(["SE0014855029"], "Autoliv's share trades, so its receipt is a second line");
        (await Home("euronext-oslo"))
            .Should()
            .Equal(["NL00150001S5"], "a share row of the same ISIN is no second line");
    }

    [Fact]
    public async Task HomeShares_CountAnIssuerRequestedLineWhoseRelevantVenueTheIssuerNeverSought()
    {
        var observedAt = DateTime.UtcNow;
        FirdsInstrumentRecord Line(
            string isin,
            string mic,
            string relevantVenue,
            bool? requested,
            string authority = EsmaFirdsClient.AuthorityCode
        ) =>
            new()
            {
                Authority = authority,
                Isin = isin,
                Mic = mic,
                IssuerRequested = requested,
                Cfi = "ESVUFB",
                RelevantCompetentAuthority = "DE",
                RelevantTradingVenue = relevantVenue,
                ObservedAt = observedAt,
            };
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AddRange(
                // The issuer sought Madrid only; a German venue that traded the new ISIN first is its relevant venue.
                Line("ES01717430J3", "XMAD", "EQTB", true),
                Line("ES01717430J3", "DMAD", "EQTB", true),
                Line("ES01717430J3", "EQTB", "EQTB", false),
                // Sought in Madrid and Paris, so neither market can claim it alone.
                Line("ES0000000002", "XMAD", "SGMU", true),
                Line("ES0000000002", "XPAR", "SGMU", true),
                Line("ES0000000002", "SGMU", "SGMU", false),
                // The FCA register homes this one in London.
                Line("GB0000000003", "XMAD", "SGMU", true),
                Line("GB0000000003", "SGMU", "SGMU", false),
                Line("GB0000000003", "XLON", "XLON", true, FcaFirdsClient.AuthorityCode),
                // Homed in Madrid the ordinary way, and also issuer-requested there.
                Line("ES0000000004", "XMAD", "XMAD", true),
                // Its first Madrid line carries no flag and Xetra's open market quotes it unsought; still Madrid's.
                Line("ES0000000005", "DMAD", "EQTB", null),
                Line("ES0000000005", "XMAD", "EQTB", true),
                Line("ES0000000005", "EQTB", "EQTB", false),
                Line("ES0000000005", "XETB", "EQTB", false),
                // A Canadian issuer's Madrid line may be secondary to a Toronto home FIRDS cannot see.
                Line("CA0000000006", "XMAD", "EQTB", true),
                Line("CA0000000006", "EQTB", "EQTB", false)
            );
        await DbContext.SaveChangesAsync();
        var records = new FirdsInstrumentRecordRepository(DbContext);

        (await records.CountHomeShares(EquityMarketCatalog.TryGet("bme"), observedAt))
            .Should()
            .Be(3);
        (await records.CountHomeShares(EquityMarketCatalog.TryGet("euronext-paris"), observedAt))
            .Should()
            .Be(0);
        (await records.CountHomeShares(EquityMarketCatalog.TryGet("xetra"), observedAt))
            .Should()
            .Be(0, "no issuer sought a German admission");
        (await records.GetLiveShareLines("ES01717430J3", observedAt))
            .Select(line => line.Mic)
            .Should()
            .BeEquivalentTo(["XMAD", "DMAD", "EQTB"]);
    }

    [Fact]
    public async Task FundAndEquityFullSets_EachRetireOnlyTheirOwnCategory()
    {
        var full = Fixture("FULINS_E_sample.xml");
        var funds = Fund(full);
        var index = new FakeIndex();
        index.AddFull(FirstFull, full, EmptyFull(full));
        index.AddFundFull(FirstFull, funds);
        await Importer(index).Import(CancellationToken.None);
        (await Rows()).Single(row => row.Isin == FundIsin).Cfi.Should().Be("CEOGES");

        // A newer equity set never restates fund lines, so it must leave them live.
        index.AddFull(SecondFull, full, EmptyFull(full));
        await Importer(index).Import(CancellationToken.None);
        (await Rows()).Single(row => row.Isin == FundIsin).RemovedAt.Should().BeNull();

        // A newer fund set that no longer states the fund retires it, and only it.
        index.AddFundFull(SecondFull, FundSet(OtherFund));
        await Importer(index).Import(CancellationToken.None);
        var rows = await Rows();
        rows.Single(row => row.Isin == FundIsin).RemovedAt.Should().NotBeNull();
        rows.Where(row => row.Isin != FundIsin).Should().OnlyContain(row => row.RemovedAt == null);
    }

    [Fact]
    public async Task ABrokenFundSet_LeavesTheShareDeltasFlowing()
    {
        var full = Fixture("FULINS_E_sample.xml");
        var index = new FakeIndex();
        index.AddFull(FirstFull, full, EmptyFull(full));
        index.AddFundFull(FirstFull, "<BizData>truncated");
        index.AddDelta(DeltaDate, 1, 1, Fixture("DLTINS_sample.xml"));

        await Importer(index).Import(CancellationToken.None);

        (await Rows())
            .Single(row => row.Isin == "DE0005558696")
            .TerminationDate.Should()
            .NotBeNull("the share delta still applies");
        (
            await DbContext
                .Set<FirdsImportRun>()
                .CountAsync(run => run.FileName.StartsWith("FULINS_C_"))
        )
            .Should()
            .Be(0, "the broken fund set records no run, so the next pass retries it");
    }

    private const string Gold = "JE00B1VS3770";
    private const string LeveragedIndex = "IE00B7Y34M31";
    private const string EndedNote = "XS2836701123";

    // FCA's debt set of 2026-12-05: the gold product on London's book and its auction book, a leveraged index note, a
    // note the register ended days later, and a company's bond the exchange lists as no commodity or note.
    [Fact]
    public async Task DebtSet_KeepsOnlyTheLinesTheExchangesOwnListNamesAndADeltaEndsThem()
    {
        var (index, notes) = LondonDebt();

        await Importer(index, notes).Import(CancellationToken.None);

        (await Debt())
            .Select(row => (row.Isin, row.Mic, row.Cfi))
            .Should()
            .BeEquivalentTo([(Gold, "XLON", "DAZSPR"), (EndedNote, "XLON", "DEXYRX")]);
        (await GetEnded()).Should().BeEmpty();

        index.AddDelta(DeltaDate, 1, 1, Fixture("DLTINS_D_terminated_sample.xml"));
        index.Downloads.Clear();
        await Importer(index, notes).Import(CancellationToken.None);

        index.Downloads.Should().ContainSingle("only the new delta is read");
        (await GetEnded()).Should().Equal(EndedNote);
        var records = new FirdsInstrumentRecordRepository(DbContext);
        (await LiveProduct(records, Gold, orDebt: true)).Cfi.Should().Be("DAZSPR");
        (await LiveProduct(records, Gold, orDebt: false))
            .Should()
            .BeNull("debt answers only for a line its exchange lists as a commodity or note");
        (await LiveProduct(records, EndedNote, orDebt: true)).Should().BeNull();
    }

    // The exchange starts naming a note after the set and a later delta were read: the set is read again for it, and the
    // delta already recorded still ends the line it terminated.
    [Fact]
    public async Task ANewlyNamedNote_IsReadFromTheStoredDebtSetAndTheDeltasSince()
    {
        var (index, notes) = LondonDebt();
        notes.Isins = [Gold];
        index.AddDelta(DeltaDate, 1, 1, Fixture("DLTINS_D_terminated_sample.xml"));
        await Importer(index, notes).Import(CancellationToken.None);
        (await Debt()).Select(row => row.Isin).Should().Equal(Gold);

        notes.Isins = [Gold, LeveragedIndex, EndedNote];
        await Importer(index, notes).Import(CancellationToken.None);

        (await Debt()).Should().HaveCount(3);
        (await GetEnded()).Should().Equal(EndedNote);
        index.Downloads.Clear();
        await Importer(index, notes).Import(CancellationToken.None);
        index.Downloads.Should().BeEmpty();
    }

    // Shares keep their deltas while the debt set cannot be read, and the pass that reads it applies those deltas too.
    [Fact]
    public async Task ABrokenDebtSet_LeavesTheShareDeltasFlowingAndIsRetriedWithThem()
    {
        var (index, notes) = LondonDebt();
        index.Broken.Add("FULINS_D_");
        index.AddDelta(DeltaDate, 1, 2, Fixture("DLTINS_sample.xml"));
        index.AddDelta(DeltaDate, 2, 2, Fixture("DLTINS_D_terminated_sample.xml"));

        await Importer(index, notes).Import(CancellationToken.None);

        (await Rows())
            .Single(row => row.Isin == "DE0005558696")
            .TerminationDate.Should()
            .NotBeNull();
        (await Debt()).Should().BeEmpty();

        index.Broken.Clear();
        await Importer(index, notes).Import(CancellationToken.None);

        (await Debt()).Select(row => row.Isin).Should().BeEquivalentTo([Gold, EndedNote]);
        (await GetEnded()).Should().Equal(EndedNote);
    }

    // Without a committed list of the exchange no debt file is even downloaded.
    [Fact]
    public async Task DebtSet_IsNeverReadWhileNoExchangeListNamesALine()
    {
        var (index, notes) = LondonDebt();
        notes.Isins = [];

        await Importer(index, notes).Import(CancellationToken.None);

        index.Downloads.Should().NotContain(name => name.StartsWith("FULINS_D_"));
        (await Debt()).Should().BeEmpty();
    }

    private static (FakeIndex Index, NoteList Notes) LondonDebt()
    {
        var index = new FakeIndex { Authority = FcaFirdsClient.AuthorityCode };
        index.AddFull(FirstFull, Fixture("FULINS_E_sample.xml"));
        index.AddDebtFull(FirstFull, Fixture("FULINS_D_sample.xml"));
        return (index, new NoteList { Isins = [Gold, EndedNote] });
    }

    private async Task<List<FirdsInstrumentRecord>> Debt() =>
        (await Rows()).Where(row => row.Cfi.StartsWith('D')).ToList();

    private Task<HashSet<string>> GetEnded() =>
        new FirdsInstrumentRecordRepository(DbContext).GetEndedIsins(
            [Gold, LeveragedIndex, EndedNote],
            FcaFirdsClient.AuthorityCode,
            ["XLON"],
            DateTime.UtcNow
        );

    private static Task<FirdsInstrumentRecord> LiveProduct(
        FirdsInstrumentRecordRepository records,
        string isin,
        bool orDebt
    ) =>
        records.GetLiveProduct(
            isin,
            FcaFirdsClient.AuthorityCode,
            ["XLON"],
            DateTime.UtcNow,
            orDebt
        );

    private const string FundIsin = "IE00B5BMR087";

    // The sample's first record restated as a UCITS ETF line on Xetra, inside a fund full file's header.
    private static string Fund(string full) =>
        OnlyFirstRecord(full)
            .Replace("PTSLB0AM0010", FundIsin)
            .Replace("ESRTFR", "CEOGES")
            .Replace("<TradgVnRltdAttrbts><Id>XLIS</Id>", "<TradgVnRltdAttrbts><Id>XETA</Id>")
            .Replace("FULINS_E_", "FULINS_C_");

    // Xetra's fund line was not stored when the fund set was read, as when the catalog starts covering a venue after
    // it. The changed coverage reads the stored sets once more for products of venues holding none: the fund arrives,
    // the share the delta terminated stays terminated, and nothing is downloaded again afterwards.
    [Fact]
    public async Task AVenueCoveredAfterTheStoredSets_GetsItsProductRowsFromThem()
    {
        var full = Fixture("FULINS_E_sample.xml");
        var index = new FakeIndex();
        index.AddFull(FirstFull, full, EmptyFull(full));
        index.AddFundFull(FirstFull, Fund(full));
        index.AddDelta(DeltaDate, 1, 1, Fixture("DLTINS_sample.xml"));
        await Importer(index).Import(CancellationToken.None);
        await DbContext
            .Set<FirdsInstrumentRecord>()
            .Where(row => row.Isin == FundIsin)
            .ExecuteDeleteAsync();
        await DbContext
            .Set<FirdsImportRun>()
            .Where(run => run.FileName.StartsWith(FirdsImportRunRepository.CoveragePrefix))
            .ExecuteDeleteAsync();
        index.Downloads.Clear();

        await Importer(index).Import(CancellationToken.None);

        var rows = await Rows();
        rows.Single(row => row.Isin == FundIsin).RemovedAt.Should().BeNull();
        rows.Single(row => row.Isin == "DE0005558696")
            .TerminationDate.Should()
            .NotBeNull("a share is never read again");
        index.Downloads.Should().Contain(name => name.StartsWith("FULINS_C_"));
        index.Downloads.Clear();
        await Importer(index).Import(CancellationToken.None);
        index.Downloads.Should().BeEmpty();
    }

    [Fact]
    public async Task RecordedFiles_AreNeverDownloadedAgain()
    {
        var full = Fixture("FULINS_E_sample.xml");
        var index = new FakeIndex();
        index.AddFull(FirstFull, full, EmptyFull(full));
        index.AddFundFull(FirstFull, Fund(full));
        index.AddDelta(DeltaDate, 1, 1, Fixture("DLTINS_sample.xml"));
        await Importer(index).Import(CancellationToken.None);
        index.Downloads.Should().HaveCount(4);

        await Importer(index).Import(CancellationToken.None);

        // Once both categories hold a full set, a run lists only from the older of the two.
        index.Downloads.Should().HaveCount(4);
        index
            .ListedSince.Should()
            .Equal(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-14), FirstFull);
        (await Rows()).Should().HaveCount(11);
        (await FileRuns().CountAsync()).Should().Be(4);
    }

    [Fact]
    public async Task ANewerFullSet_RetiresEveryLineItNoLongerStatesAndLeavesTheOnesItKeeps()
    {
        var full = Fixture("FULINS_E_sample.xml");
        var index = new FakeIndex();
        index.AddFull(FirstFull, full, EmptyFull(full));
        index.AddDelta(DeltaDate, 1, 1, Fixture("DLTINS_sample.xml"));
        await Importer(index).Import(CancellationToken.None);
        var before = (await Rows()).Single(row => row.Isin == "PTSLB0AM0010").ObservedAt;
        index.AddFull(SecondFull, OnlyFirstRecord(full));

        await Importer(index).Import(CancellationToken.None);

        var rows = await Rows();
        rows.Should().HaveCount(10, "retired lines are kept as the delisted-names record");
        var kept = rows.Single(row => row.Isin == "PTSLB0AM0010");
        kept.RemovedAt.Should().BeNull();
        kept.ObservedAt.Should()
            .Be(before, "the newer set states the line exactly as it was stored");
        rows.Where(row => row.Isin != "PTSLB0AM0010")
            .Should()
            .AllSatisfy(row => row.RemovedAt.Should().NotBeNull());
        var records = new FirdsInstrumentRecordRepository(DbContext);
        var now = DateTime.UtcNow;
        (await records.GetLive(now).CountAsync()).Should().Be(1);
        (await records.GetLiveShare("FR0005691656", EsmaFirdsClient.AuthorityCode, ["XPAR"], now))
            .Should()
            .BeNull();
        (
            await new FirdsImportRunRepository(DbContext).GetLatestFullPublication(
                EsmaFirdsClient.AuthorityCode,
                'E'
            )
        )
            .Should()
            .Be(SecondFull);
        (await FileRuns().CountAsync()).Should().Be(4);
    }

    [Fact]
    public async Task AnIncompleteFullSet_IsIgnoredUntilEveryPartIsPublished()
    {
        var full = Fixture("FULINS_E_sample.xml");
        var index = new FakeIndex();
        index.AddFull(FirstFull, full, EmptyFull(full));
        await Importer(index).Import(CancellationToken.None);
        index.AddPart(SecondFull, 1, 2, OnlyFirstRecord(full));

        await Importer(index).Import(CancellationToken.None);

        (
            await new FirdsImportRunRepository(DbContext).GetLatestFullPublication(
                EsmaFirdsClient.AuthorityCode,
                'E'
            )
        )
            .Should()
            .Be(FirstFull);
        (await Rows()).Should().HaveCount(7).And.AllSatisfy(row => row.RemovedAt.Should().BeNull());
        index.Downloads.Should().HaveCount(2);
    }

    [Fact]
    public async Task AFullPartLargerThanOneBatch_IsStoredWholeWithinTheParameterCeiling()
    {
        const int records = 5_000;
        var full = Fixture("FULINS_E_sample.xml");
        var index = new FakeIndex();
        index.AddFull(FirstFull, Synthetic(full, records));

        await Importer(index).Import(CancellationToken.None);

        (await Rows())
            .Should()
            .HaveCount(records)
            .And.AllSatisfy(row =>
            {
                row.Mic.Should().Be("XLIS");
                row.RemovedAt.Should().BeNull();
            });
        var run = await FileRuns().SingleAsync();
        (run.RowsRead, run.RowsStored).Should().Be((records, records));
    }

    [Fact]
    public async Task ATerminationReportedWithoutADate_LeavesTheLiveUniverseAtOnce()
    {
        var full = Fixture("FULINS_E_sample.xml");
        var index = new FakeIndex();
        index.AddFull(FirstFull, full, EmptyFull(full));
        var undated = Fixture("DLTINS_sample.xml")
            .Replace("<TermntnDt>2020-12-31T22:59:59Z</TermntnDt>", "");
        undated.Should().NotBe(Fixture("DLTINS_sample.xml"));
        index.AddDelta(DeltaDate, 1, 1, undated);

        await Importer(index).Import(CancellationToken.None);

        var paragon = (await Rows()).Single(row => row.Isin == "DE0005558696");
        paragon.TerminationDate.Should().BeNull();
        paragon
            .RemovedAt.Should()
            .NotBeNull("a terminated record without a date is no longer live");
        var records = new FirdsInstrumentRecordRepository(DbContext);
        (await records.GetLive(DateTime.UtcNow).Select(row => row.Isin).ToListAsync())
            .Should()
            .NotContain("DE0005558696")
            .And.Contain("PTSLB0AM0010");
    }

    // The first record of the full file repeated under fresh, check-digit-valid ISINs.
    private static string Synthetic(string full, int count)
    {
        var start = full.IndexOf("<RefData", StringComparison.Ordinal);
        var firstEnd =
            full.IndexOf("</RefData>", start, StringComparison.Ordinal) + "</RefData>".Length;
        var end = full.LastIndexOf("</RefData>", StringComparison.Ordinal) + "</RefData>".Length;
        var template = full[start..firstEnd];
        template.Should().Contain("PTSLB0AM0010");
        var records = new System.Text.StringBuilder();
        for (var index = 0; index < count; index++)
            records.Append(template.Replace("PTSLB0AM0010", Isin("PT", index)));
        return full[..start] + records + full[end..];
    }

    private static string Isin(string country, int number)
    {
        var body = country + number.ToString("D9");
        var digits = string.Concat(
            body.Select(character =>
                char.IsLetter(character) ? (character - 'A' + 10).ToString() : character.ToString()
            )
        );
        var sum = 0;
        var doubleIt = true;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index] - '0';
            if (doubleIt)
            {
                digit *= 2;
                if (digit > 9)
                    digit -= 9;
            }
            sum += digit;
            doubleIt = !doubleIt;
        }
        return body + (10 - sum % 10) % 10;
    }

    // The same header with no records: part two of a set whose equities all sit in part one.
    private static string EmptyFull(string full)
    {
        var start = full.IndexOf("<RefData", StringComparison.Ordinal);
        var end = full.LastIndexOf("</RefData>", StringComparison.Ordinal) + "</RefData>".Length;
        return full[..start] + full[end..];
    }

    private static string OnlyFirstRecord(string full)
    {
        var start = full.IndexOf("<RefData", StringComparison.Ordinal);
        var firstEnd =
            full.IndexOf("</RefData>", start, StringComparison.Ordinal) + "</RefData>".Length;
        var end = full.LastIndexOf("</RefData>", StringComparison.Ordinal) + "</RefData>".Length;
        return full[..firstEnd] + full[end..];
    }

    // London's committed commodity and note list, as the ISINs it names.
    private sealed class NoteList : IExchangeTradedProductDirectorySource
    {
        public IReadOnlyCollection<string> Isins { get; set; }

        public string SourceKey => "notes";

        public bool Supports(EquityMarket market) => market.Code == "lse";

        public Task<IReadOnlyCollection<string>> GetCommodityAndNoteIsins(
            CancellationToken cancellationToken
        ) => Task.FromResult(Isins);

        public Task<EquityMarketDirectorySnapshot> CaptureProducts(
            EquityMarket market,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<EquityMarketDirectoryProduct> Resolve(
            EquityMarket market,
            EquityMarketDirectoryRow row,
            FirdsInstrumentRecord firds,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private sealed class FakeIndex : IFirdsFileIndex
    {
        private readonly List<(FirdsFile File, byte[] Zip)> _files = [];

        public List<string> Downloads { get; } = [];
        public List<DateOnly> ListedSince { get; } = [];

        public List<string> Broken { get; } = [];
        public Func<FirdsFile, Task> BeforeDownload { get; init; }
        public string Authority { get; init; } = EsmaFirdsClient.AuthorityCode;

        public void AddFull(DateOnly publishedOn, params string[] parts)
        {
            for (var index = 0; index < parts.Length; index++)
                AddPart(publishedOn, index + 1, parts.Length, parts[index]);
        }

        public void AddPart(DateOnly publishedOn, int part, int of, string xml) =>
            Add(
                $"FULINS_E_{publishedOn:yyyyMMdd}_{part:00}of{of:00}.zip",
                FirdsFileType.Full,
                publishedOn,
                xml
            );

        public void AddFundFull(DateOnly publishedOn, string xml) =>
            Add(
                $"FULINS_C_{publishedOn:yyyyMMdd}_01of01.zip",
                FirdsFileType.Full,
                publishedOn,
                xml
            );

        public void AddDebtFull(DateOnly publishedOn, string xml) =>
            Add(
                $"FULINS_D_{publishedOn:yyyyMMdd}_01of01.zip",
                FirdsFileType.Full,
                publishedOn,
                xml
            );

        public void AddDelta(DateOnly publishedOn, int part, int of, string xml) =>
            Add(
                $"DLTINS_{publishedOn:yyyyMMdd}_{part:00}of{of:00}.zip",
                FirdsFileType.Delta,
                publishedOn,
                xml
            );

        public string Checksum(string fileName) =>
            _files.Single(entry => entry.File.FileName == fileName).File.Checksum;

        private void Add(string name, FirdsFileType type, DateOnly publishedOn, string xml)
        {
            using var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            using (
                var writer = new StreamWriter(
                    archive.CreateEntry(Path.ChangeExtension(name, ".xml")).Open()
                )
            )
                writer.Write(xml);
            var zip = buffer.ToArray();
            _files.Add(
                (
                    new FirdsFile
                    {
                        Authority = Authority,
                        FileName = name,
                        FileType = type,
                        PublishedOn = publishedOn,
                        DownloadUrl = new Uri("https://firds.esma.europa.eu/firds/" + name),
                        Checksum = Convert.ToHexStringLower(
                            System.Security.Cryptography.MD5.HashData(zip)
                        ),
                    },
                    zip
                )
            );
        }

        public Task<IReadOnlyList<FirdsFile>> ListEquityFiles(
            DateOnly publishedOnOrAfter,
            CancellationToken cancellationToken = default
        )
        {
            ListedSince.Add(publishedOnOrAfter);
            IReadOnlyList<FirdsFile> listed = _files
                .Select(entry => entry.File)
                .Where(file => file.PublishedOn >= publishedOnOrAfter)
                .OrderBy(file => file.PublishedOn)
                .ThenBy(file => file.FileName)
                .ToList();
            return Task.FromResult(listed);
        }

        public async Task<FirdsDownload> Download(
            FirdsFile file,
            CancellationToken cancellationToken = default
        )
        {
            Downloads.Add(file.FileName);
            if (BeforeDownload != null)
                await BeforeDownload(file);
            if (Broken.Any(prefix => file.FileName.StartsWith(prefix)))
                throw new HttpRequestException("The authority did not answer.");
            var zip = _files.Single(entry => entry.File.FileName == file.FileName).Zip;
            var path = Path.Combine(
                Path.GetTempPath(),
                "firds-test-" + Guid.NewGuid().ToString("N") + ".zip"
            );
            await File.WriteAllBytesAsync(path, zip, cancellationToken);
            return new FirdsDownload(file, path, zip.Length);
        }
    }
}
