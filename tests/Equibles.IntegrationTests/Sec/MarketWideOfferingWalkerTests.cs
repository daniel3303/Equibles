using System.IO.Compression;
using System.Net;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Walks EDGAR's recorded daily index of 4 December 2026 (TestAssets/Sec/DailyIndex, parsed by the
/// real client) with the recorded notices it lists; every other notice reads as not served.
/// </summary>
public class MarketWideOfferingWalkerTests : IDisposable
{
    private static readonly DateOnly RecordedDay = new(2026, 12, 4);

    // 07:00 Eastern on 5 December: the 4 December index is final.
    private static readonly DateTime DayAfterRecordedDay = new(
        2026,
        12,
        5,
        12,
        0,
        0,
        DateTimeKind.Utc
    );

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly Dictionary<string, byte[]> _served = new(StringComparer.Ordinal);
    private int _recordedDayIndexReads;

    public MarketWideOfferingWalkerTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new SecTestModuleConfiguration()
        );

        var recordedIndex = new SecEdgarClient(
            new HttpClient(new RecordedIndexHandler()),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string> { ["Sec:ContactEmail"] = "test@example.com" }
                )
                .Build()
        );
        _edgar
            .GetDailyIndexForForms(
                Arg.Any<DateOnly>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                if (call.ArgAt<DateOnly>(0) != RecordedDay)
                    return Task.FromResult(new List<EdgarDailyIndexEntry>());
                _recordedDayIndexReads++;
                return recordedIndex.GetDailyIndexForForms(
                    RecordedDay,
                    call.ArgAt<IReadOnlyCollection<string>>(1)
                );
            });
        _edgar
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromResult(
                    _served.GetValueOrDefault($"{call.ArgAt<string>(1)}/{call.ArgAt<string>(2)}")
                        ?? Array.Empty<byte>()
                )
            );
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task Walk_Crowdfunding_StoresEachNoticeOnceAndLinksAHeldFilerByCik()
    {
        var held = SeedIssuer("EZTX", "0002042609");
        // Eliaz's June C is already stored as its offering's latest; the recorded C/A restates it.
        _dbContext.Add(
            new CrowdfundingOffering
            {
                AccessionNumber = "0001872856-26-000220",
                FilerCik = "0002042609",
                FileNumber = "020-37169",
                FormType = DocumentType.FormC,
                FilingDate = new DateOnly(2026, 6, 10),
                IsLatestNotice = true,
            }
        );
        await _dbContext.SaveChangesAsync();
        Serve("Crowdfunding", "c-violet-marlowe-0002165143-26-000001", "0002165143-26-000001");
        Serve("Crowdfunding", "ca-eliaz-0001872856-26-000381", "0001872856-26-000381");
        var walker = Walker();
        var lane = CrowdfundingLane();

        var result = await walker.Walk(lane, DayAfterRecordedDay, 1, CancellationToken.None);

        // The day lists Violet & Marlowe's C, Eliaz's C/A and a third C EDGAR does not serve here.
        result.Documents.Should().Be(3);
        result.Stored.Should().Be(2);
        result.MoreQueued.Should().BeTrue();
        result.Stopped.Should().BeFalse();
        var stored = await _dbContext
            .Set<CrowdfundingOffering>()
            .OrderBy(o => o.AccessionNumber)
            .ToListAsync();
        stored
            .Where(o => o.AccessionNumber != "0001872856-26-000220")
            .Select(o => (o.AccessionNumber, o.FileNumber, o.EquityIssuerId))
            .Should()
            .Equal(
                ("0001872856-26-000381", "020-37169", held.Id),
                ("0002165143-26-000001", "020-37566", (Guid?)null)
            );
        stored
            .Select(o => (o.AccessionNumber, o.IsLatestNotice))
            .Should()
            .Equal(
                ("0001872856-26-000220", false),
                ("0001872856-26-000381", true),
                ("0002165143-26-000001", true)
            );

        var cursors = await States(lane);
        cursors["CrowdfundingOfferings.Live"].Should().Be(RecordedDay);
        cursors["CrowdfundingOfferings.Backfill"].Should().Be(RecordedDay);

        // The next cycle resumes below the day it finished and never re-reads stored notices.
        var resumed = await walker.Walk(lane, DayAfterRecordedDay, 1, CancellationToken.None);

        _recordedDayIndexReads.Should().Be(1);
        resumed.Stored.Should().Be(0);
        resumed.MoreQueued.Should().BeFalse();
        (await States(lane))["CrowdfundingOfferings.Backfill"].Should().Be(lane.HistoryStart);
        (await _dbContext.Set<CrowdfundingOffering>().CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task Walk_Crowdfunding_LinksANoticeOnceItsFilerBecomesHeld()
    {
        Serve("Crowdfunding", "c-violet-marlowe-0002165143-26-000001", "0002165143-26-000001");
        var walker = Walker();
        var lane = CrowdfundingLane();
        await walker.Walk(lane, DayAfterRecordedDay, 1, CancellationToken.None);
        var issuer = SeedIssuer("VMAR", "2165143");

        var result = await walker.Walk(
            lane,
            DayAfterRecordedDay + MarketWideOfferingWalker.LinkInterval,
            1,
            CancellationToken.None
        );

        result.Linked.Should().Be(1);
        (await _dbContext.Set<CrowdfundingOffering>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(issuer.Id);
    }

    [Fact]
    public async Task Walk_Outage_HoldsTheCursorOnTheDay()
    {
        _edgar
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<byte[]>>(_ =>
                throw new HttpRequestException("throttled", null, HttpStatusCode.Forbidden)
            );
        var lane = CrowdfundingLane();

        var result = await Walker().Walk(lane, DayAfterRecordedDay, 1, CancellationToken.None);

        result.Stopped.Should().BeTrue();
        result.Stored.Should().Be(0);
        (await States(lane)).Should().NotContainKey("CrowdfundingOfferings.Backfill");
    }

    [Fact]
    public async Task Walk_FormD_CompletesTheIssuerFeedsRowAndStoresPrivateFilers()
    {
        var ecp = SeedIssuer("ECPL", "0000000042");
        // The issuer feed stored ECP's D/A before filer CIKs were kept.
        _dbContext.Add(
            new FormDFiling
            {
                EquityIssuerId = ecp.Id,
                AccessionNumber = "0001161148-26-000001",
                FilingDate = RecordedDay,
                IsAmendment = true,
                EntityName = "ECP Liquid Fund 1 LLC",
            }
        );
        await _dbContext.SaveChangesAsync();
        Serve("FormD", "da-ecp-liquid-fund-0001161148-26-000001", "0001161148-26-000001");
        Serve("FormD", "d-berkshire-lending-0002166715-26-000001", "0002166715-26-000001");

        var result = await Walker()
            .Walk(FormDLane(), DayAfterRecordedDay, 2, CancellationToken.None);

        // ECP's stored row is completed ahead of history, so the day stores only the private filer.
        result.Stored.Should().Be(1);
        var filings = await _dbContext
            .Set<FormDFiling>()
            .OrderBy(f => f.AccessionNumber)
            .ToListAsync();
        filings
            .Select(f =>
                (f.AccessionNumber, f.EquityIssuerId, f.FilerCik, f.FileNumber, f.IsLatestNotice)
            )
            .Should()
            .Equal(
                ("0001161148-26-000001", ecp.Id, "0001161148", "021-192113", true),
                ("0002166715-26-000001", (Guid?)null, "0002166715", "021-606990", true)
            );
    }

    [Fact]
    public async Task Walk_FormD_StoredNoticesWithoutAFileNumber_AreReadNewestFirstBeforeHistory()
    {
        var liquidPiston = SeedIssuer("LPTN", "0001446275");
        // The issuer feed stored an offering's D and D/A before file numbers were kept, so each
        // stands alone and both are served until they are read again.
        _dbContext.AddRange(
            new FormDFiling
            {
                EquityIssuerId = liquidPiston.Id,
                AccessionNumber = "0001446275-19-000002",
                FilingDate = new DateOnly(2019, 3, 22),
                EntityName = "LiquidPiston, Inc.",
            },
            new FormDFiling
            {
                EquityIssuerId = liquidPiston.Id,
                AccessionNumber = "0001446275-19-000003",
                FilingDate = new DateOnly(2019, 6, 7),
                IsAmendment = true,
                EntityName = "LiquidPiston, Inc.",
            }
        );
        await _dbContext.SaveChangesAsync();
        Serve("FormD", "d-liquidpiston-0001446275-19-000002", "0001446275-19-000002");
        Serve("FormD", "da-liquidpiston-0001446275-19-000003", "0001446275-19-000003");
        var walker = Walker();
        var lane = FormDLane();

        var first = await walker.Walk(lane, DayAfterRecordedDay, 1, CancellationToken.None);

        first.MoreQueued.Should().BeTrue();
        _recordedDayIndexReads.Should().Be(0);
        (await FormDChain())
            .Should()
            .Equal(
                ("0001446275-19-000002", null, null, true),
                ("0001446275-19-000003", "0001446275", "021-335529", true)
            );

        await walker.Walk(lane, DayAfterRecordedDay, 1, CancellationToken.None);

        (await FormDChain())
            .Should()
            .Equal(
                ("0001446275-19-000002", "0001446275", "021-335529", false),
                ("0001446275-19-000003", "0001446275", "021-335529", true)
            );
    }

    [Fact]
    public async Task Walk_FormD_StoredNoticeEdgarServesUnderNoIssuerCik_IsLeftForItsDayToRead()
    {
        var issuer = SeedIssuer("MRGD", "0000000077");
        // The feed also reads notices filed under a merged-in predecessor's CIK.
        issuer.SecondaryCiks = ["0000000078"];
        _dbContext.Add(
            new FormDFiling
            {
                EquityIssuerId = issuer.Id,
                AccessionNumber = "0000000078-19-000001",
                FilingDate = new DateOnly(2019, 1, 2),
                EntityName = "Predecessor Ltd",
            }
        );
        await _dbContext.SaveChangesAsync();
        var lane = FormDLane();

        await Walker().Walk(lane, DayAfterRecordedDay, 1, CancellationToken.None);

        foreach (var cik in new[] { "77", "78" })
            await _edgar
                .Received(1)
                .GetDocumentFileBytes(
                    cik,
                    "0000000078-19-000001",
                    "0000000078-19-000001.txt",
                    Arg.Any<CancellationToken>()
                );
        (await FormDChain()).Should().Equal(("0000000078-19-000001", "0000000077", null, true));
        (await lane.CompleteAccessions(["0000000078-19-000001"], CancellationToken.None))
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task IssuerFeed_NoticeTheMarketWideReaderStored_IsClaimedNotDuplicated()
    {
        Serve("FormD", "d-berkshire-lending-0002166715-26-000001", "0002166715-26-000001");
        await Walker().Walk(FormDLane(), DayAfterRecordedDay, 1, CancellationToken.None);
        // The co-issuer is held later; its submissions feed lists the same accession.
        var coIssuer = SeedIssuer("BLFA", "0002166714");
        var feed = FeedProcessor();

        // The scraper hands Process only accessions the feed does not know yet.
        (await feed.FilterKnownAccessions(["0002166715-26-000001"]))
            .Should()
            .BeEmpty();
        var imported = await feed.Process(
            new FilingData
            {
                Cik = "2166714",
                AccessionNumber = "0002166715-26-000001",
                FilingDate = RecordedDay,
                Form = "D",
            },
            coIssuer
        );

        imported.Should().BeFalse();
        var filing = await _dbContext.Set<FormDFiling>().AsNoTracking().SingleAsync();
        filing.EquityIssuerId.Should().Be(coIssuer.Id);
        (await feed.FilterKnownAccessions(["0002166715-26-000001"]))
            .Should()
            .Equal("0002166715-26-000001");
    }

    [Fact]
    public async Task IssuerFeed_NewerNoticeOfAStoredOffering_TakesItsLatestFlag()
    {
        var ecp = SeedIssuer("ECPL", "0001161148");
        // The market-wide reader stored an older notice of ECP's offering.
        _dbContext.Add(
            new FormDFiling
            {
                AccessionNumber = "0001161148-25-000001",
                FilerCik = "0001161148",
                FileNumber = "021-192113",
                FilingDate = new DateOnly(2025, 12, 4),
                EntityName = "ECP Liquid Fund 1 LLC",
            }
        );
        await _dbContext.SaveChangesAsync();
        _edgar
            .GetDocumentContent(Arg.Any<FilingData>())
            .Returns(
                File.ReadAllText(
                    Path.Combine(
                        "TestAssets",
                        "Sec",
                        "FormD",
                        "da-ecp-liquid-fund-0001161148-26-000001.txt"
                    )
                )
            );

        var imported = await FeedProcessor()
            .Process(
                new FilingData
                {
                    Cik = "1161148",
                    AccessionNumber = "0001161148-26-000001",
                    FilingDate = RecordedDay,
                    Form = "D/A",
                },
                ecp
            );

        imported.Should().BeTrue();
        var notices = await _dbContext
            .Set<FormDFiling>()
            .AsNoTracking()
            .OrderBy(f => f.AccessionNumber)
            .Select(f => new
            {
                f.AccessionNumber,
                f.FileNumber,
                f.IsLatestNotice,
            })
            .ToListAsync();
        notices
            .Select(n => (n.AccessionNumber, n.FileNumber, n.IsLatestNotice))
            .Should()
            .Equal(
                ("0001161148-25-000001", "021-192113", false),
                ("0001161148-26-000001", "021-192113", true)
            );
    }

    private FormDFilingProcessor FeedProcessor()
    {
        var services = new ServiceCollection()
            .AddSingleton(_dbContext)
            .AddSingleton(_edgar)
            .AddScoped<FormDFilingRepository>()
            .BuildServiceProvider();
        return new FormDFilingProcessor(
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<FormDFilingProcessor>.Instance,
            new ErrorReporter(
                services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<ErrorReporter>.Instance
            )
        );
    }

    private async Task<
        List<(string Accession, string FilerCik, string FileNumber, bool Latest)>
    > FormDChain() =>
        (
            await _dbContext
                .Set<FormDFiling>()
                .AsNoTracking()
                .OrderBy(f => f.AccessionNumber)
                .ToListAsync()
        )
            .Select(f => (f.AccessionNumber, f.FilerCik, f.FileNumber, f.IsLatestNotice))
            .ToList();

    private EquityIssuer SeedIssuer(string ticker, string cik)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: cik
        );
        _dbContext.Set<EquityIssuer>().Add(issuer);
        _dbContext.SaveChanges();
        return issuer;
    }

    // Serves a recorded notice's files; EDGAR answers any other file with a 404.
    private void Serve(string folder, string fixture, string accession)
    {
        var directory = Path.Combine("TestAssets", "Sec", folder);
        if (folder == "FormD")
        {
            _served[$"{accession}/{accession}.txt"] = File.ReadAllBytes(
                Path.Combine(directory, fixture + ".txt")
            );
            return;
        }

        _served[$"{accession}/primary_doc.xml"] = File.ReadAllBytes(
            Path.Combine(directory, fixture + ".xml")
        );
        _served[$"{accession}/{accession}.hdr.sgml"] = File.ReadAllBytes(
            Path.Combine(directory, fixture + ".hdr.sgml")
        );
    }

    private MarketWideOfferingWalker Walker() =>
        new(
            _edgar,
            new EquityIssuerRepository(_dbContext),
            new BackfillStateRepository(_dbContext),
            _dbContext,
            NullLogger<MarketWideOfferingWalker>.Instance
        );

    private CrowdfundingOfferingLane CrowdfundingLane() =>
        new(
            _edgar,
            _dbContext,
            new CrowdfundingOfferingRepository(_dbContext),
            NullLogger<CrowdfundingOfferingLane>.Instance
        );

    private FormDMarketWideLane FormDLane() =>
        new(
            _edgar,
            _dbContext,
            new FormDFilingRepository(_dbContext),
            NullLogger<FormDMarketWideLane>.Instance
        );

    private async Task<Dictionary<string, DateOnly>> States(MarketWideOfferingLane lane) =>
        await _dbContext
            .Set<BackfillState>()
            .AsNoTracking()
            .Where(s => s.Name.StartsWith(lane.Name) && s.Floor != null)
            .ToDictionaryAsync(s => s.Name, s => DateOnly.FromDateTime(s.Floor.Value));

    private sealed class RecordedIndexHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            await using var compressed = File.OpenRead(
                Path.Combine("TestAssets", "Sec", "DailyIndex", "master.20261204.idx.gz")
            );
            await using var index = new GZipStream(compressed, CompressionMode.Decompress);
            using var reader = new StreamReader(index);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(await reader.ReadToEndAsync(cancellationToken)),
            };
        }
    }
}
