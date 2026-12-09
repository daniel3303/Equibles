using System.Net;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.IntegrationTests.Sec;

// Record-replay: every notice is a real EDGAR capture under TestAssets/Sec/OfferingNotices, listed
// on the day EDGAR's daily index listed it. LiquidPiston (CIK 1446275) filed offering 020-36993 as
// C 2026-04-14, C/A 06-04, C/A 08-12, C-U 10-19 and C-U 11-30, and Form D offering 021-335529 as
// D 2019-03-22 and D/A 2019-06-07. Stoke Factory (CIK 2134309) amended offering 020-37105 on
// 2026-08-19 and withdrew it on 11-30.
public class OfferingNoticeSweepTests
{
    private const string Assets = "TestAssets/Sec/OfferingNotices";
    private const string LiquidPistonCik = "1446275";

    private static readonly IndexRow[] CrowdfundingRows =
    [
        new("2026-04-14", "C", LiquidPistonCik, "0001446275-26-000005"),
        new("2026-06-04", "C/A", LiquidPistonCik, "0001446275-26-000008"),
        new("2026-08-12", "C/A", LiquidPistonCik, "0001446275-26-000011"),
        new("2026-10-19", "C-U", LiquidPistonCik, "0001446275-26-000013"),
        new("2026-11-30", "C-U", LiquidPistonCik, "0001446275-26-000014"),
        new("2026-11-30", "C-TR", "1769595", "0001769595-26-000003"),
        new("2026-11-30", "C-W", "2134309", "0002134309-26-000007"),
        new("2026-08-19", "C/A", "2134309", "0002134309-26-000006"),
        // The index filter matches prefixes, so "C" also lists correspondence.
        new("2026-11-30", "CORRESP", LiquidPistonCik, "0001446275-26-000099"),
        new("2026-01-28", "C-AR", LiquidPistonCik, "0001683168-26-000581"),
        new("2026-06-10", "C-AR/A", LiquidPistonCik, "0001683168-26-004687"),
    ];

    private static readonly IndexRow[] FormDRows =
    [
        new("2019-03-22", "D", LiquidPistonCik, "0001446275-19-000002"),
        new("2019-06-07", "D/A", LiquidPistonCik, "0001446275-19-000003"),
        new("2026-12-04", "D/A", "1161148", "0001161148-26-000001"),
    ];

    // ── Cursors ──

    [Fact]
    public async Task Run_FirstCycle_StartsForwardAtTheLatestFinalDayAndHandsHistoryToBackfill()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));

        var result = await harness.Run(maxRequests: 100, backfill: false);

        result.Stored.Should().Be(3);
        (await harness.Floor("OfferingNotices.Crowdfunding.Forward"))
            .Should()
            .Be(new DateOnly(2026, 11, 30));
        (await harness.Floor("OfferingNotices.Crowdfunding.Backfill"))
            .Should()
            .Be(new DateOnly(2026, 11, 30));
        await harness
            .Edgar.DidNotReceive()
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                "0001446275-26-000099",
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Run_BudgetSpentMidDay_HoldsTheDayAndResumesWithoutRefetching()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));
        await harness.SeedCursors("Crowdfunding", forward: new DateOnly(2026, 11, 29));

        // The day's index plus one notice (its XML and header).
        var first = await harness.Run(maxRequests: 3, backfill: false);

        first.Stored.Should().Be(1);
        first.MoreWorkQueued.Should().BeTrue();
        (await harness.Floor("OfferingNotices.Crowdfunding.Forward"))
            .Should()
            .Be(new DateOnly(2026, 11, 29));

        var second = await harness.Run(maxRequests: 100, backfill: false);

        second.Stored.Should().Be(2);
        second.MoreWorkQueued.Should().BeFalse();
        (await harness.Floor("OfferingNotices.Crowdfunding.Forward"))
            .Should()
            .Be(new DateOnly(2026, 11, 30));
        (await harness.Db.Set<CrowdfundingOffering>().CountAsync()).Should().Be(3);
        await harness
            .Edgar.Received(1)
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                "0001446275-26-000014",
                "primary_doc.xml",
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Run_DailyIndexFails_HoldsTheCursor()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));
        await harness.SeedCursors("Crowdfunding", forward: new DateOnly(2026, 11, 29));
        harness
            .Edgar.GetDailyIndexForForms(
                new DateOnly(2026, 11, 30),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new HttpRequestException("throttled", null, HttpStatusCode.Forbidden));

        var result = await harness.Run(maxRequests: 100, backfill: false);

        result.Stored.Should().Be(0);
        result.MoreWorkQueued.Should().BeFalse();
        (await harness.Floor("OfferingNotices.Crowdfunding.Forward"))
            .Should()
            .Be(new DateOnly(2026, 11, 29));
    }

    [Fact]
    public async Task Run_OneNoticeFailsToFetch_StoresTheRestAndReadsTheDayAgain()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));
        await harness.SeedCursors("Crowdfunding", forward: new DateOnly(2026, 11, 29));
        harness
            .Edgar.GetDocumentFileBytes(
                Arg.Any<string>(),
                "0001769595-26-000003",
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new HttpRequestException("reset"));

        var first = await harness.Run(maxRequests: 100, backfill: false);

        first.Stored.Should().Be(2);
        (await harness.Floor("OfferingNotices.Crowdfunding.Forward"))
            .Should()
            .Be(new DateOnly(2026, 11, 29));

        harness.ServeFixtures();
        var second = await harness.Run(maxRequests: 100, backfill: false);

        second.Stored.Should().Be(1);
        (await harness.Floor("OfferingNotices.Crowdfunding.Forward"))
            .Should()
            .Be(new DateOnly(2026, 11, 30));
    }

    // ── Chain rule ──

    [Fact]
    public async Task Run_NoticesBackfilledBehindANewerOne_LeaveTheNewestTermsNoticeLatest()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));
        var issuer = await harness.SeedHeldIssuer("0001446275");

        await harness.Run(maxRequests: 400, backfill: true);

        var offering = await harness
            .Db.Set<CrowdfundingOffering>()
            .Where(o => o.FileNumber == "020-36993")
            .ToListAsync();
        offering.Should().HaveCount(5);
        offering
            .Where(o => o.IsLatestNotice)
            .Select(o => o.AccessionNumber)
            .Should()
            .Equal("0001446275-26-000014");
        offering.Should().OnlyContain(o => o.EquityIssuerId == issuer.Id);

        // Annual reports join their offering's chain but never state its terms.
        var reports = await harness
            .Db.Set<CrowdfundingOffering>()
            .Where(o => o.FileNumber == "020-23032")
            .ToListAsync();
        reports.Should().HaveCount(2);
        reports.Should().OnlyContain(o => !o.IsLatestNotice);
    }

    [Fact]
    public async Task Run_StandaloneNotices_AreEachTheirOwnLatestNotice()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));
        await harness.SeedCursors("Crowdfunding", forward: new DateOnly(2026, 11, 29));

        await harness.Run(maxRequests: 100, backfill: false);

        var latest = await harness
            .Db.Set<CrowdfundingOffering>()
            .Where(o => o.IsLatestNotice)
            .Select(o => o.AccessionNumber)
            .ToListAsync();
        // A C-TR or C-W reports on an offering; only the C-U restates its terms.
        latest.Should().Equal("0001446275-26-000014");
    }

    [Fact]
    public async Task Run_WithdrawnOffering_KeepsItsTermsLatestAndCarriesTheWithdrawal()
    {
        // The first cycle reads the withdrawal forward, then backfills the amendment behind it.
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));

        await harness.Run(maxRequests: 400, backfill: true);

        var chain = await harness
            .Db.Set<CrowdfundingOffering>()
            .Where(o => o.FileNumber == "020-37105")
            .OrderBy(o => o.FilingDate)
            .ToListAsync();
        chain
            .Select(o => o.AccessionNumber)
            .Should()
            .Equal("0002134309-26-000006", "0002134309-26-000007");
        chain.Select(o => o.IsLatestNotice).Should().Equal(true, false);
        chain.Select(o => o.WithdrawnOn).Should().Equal(new DateOnly(2026, 11, 30), null);
        chain[0].TargetAmount.Should().NotBeNull();
    }

    // ── Form D ──

    [Fact]
    public async Task Run_FormDChain_LeavesOnlyTheAmendmentLatest()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2019, 6, 7));
        await harness.SeedCursors("Crowdfunding", forward: new DateOnly(2019, 6, 7));

        await harness.Run(maxRequests: 200, backfill: true);

        var chain = await harness
            .Db.Set<FormDFiling>()
            .Where(f => f.FileNumber == "021-335529")
            .OrderBy(f => f.FilingDate)
            .ToListAsync();
        chain
            .Select(f => f.AccessionNumber)
            .Should()
            .Equal("0001446275-19-000002", "0001446275-19-000003");
        chain.Select(f => f.IsLatestNotice).Should().Equal(false, true);
        chain[1].TotalOfferingAmount.Should().Be(250000);
        chain.Should().OnlyContain(f => f.FilerCik == LiquidPistonCik && f.EquityIssuerId == null);
    }

    [Fact]
    public async Task Run_IndefiniteFormDAmounts_StoreNullFlaggedIndefinite()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 12, 4));
        await harness.SeedCursors("FormD", forward: new DateOnly(2026, 12, 3));

        await harness.Run(maxRequests: 100, backfill: false);

        var notice = await harness.Db.Set<FormDFiling>().SingleAsync();
        notice.AccessionNumber.Should().Be("0001161148-26-000001");
        notice.IndustryGroup.Should().Be("Pooled Investment Fund");
        notice.TotalOfferingAmount.Should().BeNull();
        notice.IsOfferingAmountIndefinite.Should().BeTrue();
        notice.TotalRemaining.Should().BeNull();
        notice.IsRemainingIndefinite.Should().BeTrue();
        notice.FileNumber.Should().Be("021-192113");
        // Its original notice predates the data read, so the amendment stands as the latest.
        notice.IsLatestNotice.Should().BeTrue();
    }

    // Rows the issuer feed stored before filer CIKs and file numbers were read.
    [Fact]
    public async Task Run_FormDTheIssuerFeedStoredEarlier_IsEnrichedNotDuplicated()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2019, 6, 7));
        await harness.SeedCursors("Crowdfunding", forward: new DateOnly(2019, 6, 7));
        var issuer = await harness.SeedHeldIssuer("0001446275");
        harness
            .Db.Set<FormDFiling>()
            .Add(
                new FormDFiling
                {
                    EquityIssuerId = issuer.Id,
                    AccessionNumber = "0001446275-19-000002",
                    FilingDate = new DateOnly(2019, 3, 22),
                    EntityName = "LIQUIDPISTON, INC.",
                    IsLatestNotice = true,
                }
            );
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();

        await harness.Run(maxRequests: 200, backfill: true);

        var chain = await harness.Db.Set<FormDFiling>().OrderBy(f => f.FilingDate).ToListAsync();
        chain.Should().HaveCount(2);
        chain.Should().OnlyContain(f => f.EquityIssuerId == issuer.Id);
        chain.Should().OnlyContain(f => f.FilerCik == LiquidPistonCik);
        chain.Should().OnlyContain(f => f.FileNumber == "021-335529");
        chain.Select(f => f.IsLatestNotice).Should().Equal(false, true);
    }

    // The sweep reads these again ahead of history, newest first, within the cycle's budget.
    [Fact]
    public async Task Run_FormDStoredUnreadOutsideTheSweptDays_IsReadNewestFirst()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));
        await harness.SeedCursors("Crowdfunding", forward: new DateOnly(2026, 11, 30));
        await harness.SeedCursors("FormD", forward: new DateOnly(2026, 11, 30));
        var issuer = await harness.SeedHeldIssuer("0001446275");
        harness
            .Db.Set<FormDFiling>()
            .AddRange(
                new FormDFiling
                {
                    EquityIssuerId = issuer.Id,
                    AccessionNumber = "0001446275-19-000002",
                    FilingDate = new DateOnly(2019, 3, 22),
                    IsLatestNotice = true,
                },
                new FormDFiling
                {
                    EquityIssuerId = issuer.Id,
                    AccessionNumber = "0001446275-19-000003",
                    FilingDate = new DateOnly(2019, 6, 7),
                    IsAmendment = true,
                    IsLatestNotice = true,
                }
            );
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();

        var first = await harness.Run(maxRequests: 1, backfill: false);

        first.MoreWorkQueued.Should().BeTrue();
        var amendment = await harness
            .Db.Set<FormDFiling>()
            .AsNoTracking()
            .SingleAsync(f => f.AccessionNumber == "0001446275-19-000003");
        amendment.FileNumber.Should().Be("021-335529");

        var second = await harness.Run(maxRequests: 10, backfill: false);

        second.MoreWorkQueued.Should().BeFalse();
        var chain = await harness
            .Db.Set<FormDFiling>()
            .AsNoTracking()
            .OrderBy(f => f.FilingDate)
            .ToListAsync();
        chain.Should().OnlyContain(f => f.FilerCik == LiquidPistonCik);
        chain.Should().OnlyContain(f => f.FileNumber == "021-335529");
        chain.Should().OnlyContain(f => f.EquityIssuerId == issuer.Id);
        chain.Select(f => f.IsLatestNotice).Should().Equal(false, true);
    }

    // A held co-issuer's feed lists a notice the sweep stored under an unheld primary issuer.
    [Fact]
    public async Task IssuerFeed_FormDTheSweepStoredWithoutAnIssuer_IsClaimedNotStoredAgain()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2019, 3, 22));
        await harness.SeedCursors("FormD", forward: new DateOnly(2019, 3, 21));
        await harness.Run(maxRequests: 100, backfill: false);
        var coIssuer = await harness.SeedHeldIssuer("0002000001");
        var processor = harness.FormDIssuerFeed();

        var known = await processor.FilterKnownAccessions(["0001446275-19-000002"]);
        var stored = await processor.Process(
            new FilingData
            {
                Cik = "0002000001",
                AccessionNumber = "0001446275-19-000002",
                Form = "D",
                FilingDate = new DateOnly(2019, 3, 22),
            },
            coIssuer
        );

        known.Should().BeEmpty();
        stored.Should().BeFalse();
        var filing = await harness.Db.Set<FormDFiling>().AsNoTracking().SingleAsync();
        filing.EquityIssuerId.Should().Be(coIssuer.Id);
        filing.FilerCik.Should().Be(LiquidPistonCik);
        (await processor.FilterKnownAccessions(["0001446275-19-000002"]))
            .Should()
            .Equal("0001446275-19-000002");
    }

    [Fact]
    public async Task IssuerFeed_FormDTheSweepAlreadyStored_IsNotStoredAgain()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2019, 3, 22));
        await harness.SeedCursors("FormD", forward: new DateOnly(2019, 3, 21));
        await harness.Run(maxRequests: 100, backfill: false);
        var issuer = await harness.SeedHeldIssuer("0001446275");

        var processor = harness.FormDIssuerFeed();
        var stored = await processor.Process(
            new FilingData
            {
                Cik = "0001446275",
                AccessionNumber = "0001446275-19-000002",
                Form = "D",
                FilingDate = new DateOnly(2019, 3, 22),
            },
            issuer
        );

        stored.Should().BeFalse();
        (await harness.Db.Set<FormDFiling>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task IssuerFeed_FormD_ReadsTheFilerCikAndFileNumberSoTheSweepSkipsIt()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2019, 3, 22));
        var issuer = await harness.SeedHeldIssuer("0001446275");
        await harness
            .FormDIssuerFeed()
            .Process(
                new FilingData
                {
                    Cik = "0001446275",
                    AccessionNumber = "0001446275-19-000002",
                    Form = "D",
                    FilingDate = new DateOnly(2019, 3, 22),
                },
                issuer
            );
        await harness.SeedCursors("FormD", forward: new DateOnly(2019, 3, 21));
        harness.Edgar.ClearReceivedCalls();

        await harness.Run(maxRequests: 100, backfill: false);

        var filing = await harness.Db.Set<FormDFiling>().SingleAsync();
        filing.FilerCik.Should().Be(LiquidPistonCik);
        filing.FileNumber.Should().Be("021-335529");
        filing.EquityIssuerId.Should().Be(issuer.Id);
        await harness
            .Edgar.DidNotReceive()
            .GetDocumentContent(
                "0001446275-19-000002",
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    // ── Issuer links ──

    [Fact]
    public async Task Run_FilerHeldAfterItsNoticesWereStored_LinksThem()
    {
        var harness = new Harness(latestFinalDay: new DateOnly(2026, 11, 30));
        await harness.SeedCursors("Crowdfunding", forward: new DateOnly(2026, 11, 29));
        await harness.Run(maxRequests: 100, backfill: false);
        var issuer = await harness.SeedHeldIssuer("0001446275");

        var result = await harness.Run(maxRequests: 0, backfill: false, linkHeldIssuers: true);

        result.Linked.Should().Be(1);
        var linked = await harness
            .Db.Set<CrowdfundingOffering>()
            .Where(o => o.EquityIssuerId == issuer.Id)
            .Select(o => o.AccessionNumber)
            .ToListAsync();
        linked.Should().Equal("0001446275-26-000014");
    }

    // ── Harness ──

    private sealed record IndexRow(string Day, string Form, string Cik, string AccessionNumber)
    {
        public DateOnly IndexDay => DateOnly.Parse(Day);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Harness
    {
        private readonly DateOnly _latestFinalDay;

        public EquiblesFinancialDbContext Db { get; } =
            TestDbContextFactory.Create(
                new CommonStocksModuleConfiguration(),
                new SecTestModuleConfiguration(),
                new ErrorsModuleConfiguration()
            );

        public ISecEdgarClient Edgar { get; } = Substitute.For<ISecEdgarClient>();

        public Harness(DateOnly latestFinalDay)
        {
            _latestFinalDay = latestFinalDay;
            Edgar
                .GetDailyIndexForForms(
                    Arg.Any<DateOnly>(),
                    Arg.Any<IReadOnlyCollection<string>>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    var day = call.ArgAt<DateOnly>(0);
                    var prefixes = call.ArgAt<IReadOnlyCollection<string>>(1);
                    return CrowdfundingRows
                        .Concat(FormDRows)
                        .Where(row => row.IndexDay == day)
                        .Where(row =>
                            prefixes.Any(prefix =>
                                row.Form.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            )
                        )
                        .Select(row => new EdgarDailyIndexEntry
                        {
                            FormType = row.Form,
                            Cik = row.Cik,
                            AccessionNumber = row.AccessionNumber,
                            DateFiled = day,
                            StatedFilingDate = day,
                        })
                        .ToList();
                });
            ServeFixtures();
        }

        public void ServeFixtures()
        {
            Edgar
                .GetDocumentFileBytes(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    var accession = call.ArgAt<string>(1);
                    var file = call.ArgAt<string>(2);
                    var path = file.EndsWith(".hdr.sgml", StringComparison.Ordinal)
                        ? $"{Assets}/{accession}.hdr.sgml"
                        : $"{Assets}/{accession}.{file}";
                    return File.Exists(path) ? File.ReadAllBytes(path) : [];
                });
            Edgar
                .GetDocumentContent(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call => File.ReadAllText($"{Assets}/{call.ArgAt<string>(0)}.txt"));
            Edgar
                .GetDocumentContent(Arg.Any<FilingData>())
                .Returns(call =>
                    File.ReadAllText($"{Assets}/{call.ArgAt<FilingData>(0).AccessionNumber}.txt")
                );
        }

        public async Task<EquityIssuer> SeedHeldIssuer(string cik)
        {
            var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "LQPT",
                Name: "LiquidPiston, Inc.",
                Cik: cik
            );
            Db.Set<EquityIssuer>().Add(issuer);
            await Db.SaveChangesAsync();
            return issuer;
        }

        // Starts a lane past its first cycle, with history already read.
        public async Task SeedCursors(string lane, DateOnly forward)
        {
            Db.Set<BackfillState>()
                .AddRange(
                    new BackfillState
                    {
                        Name = $"OfferingNotices.{lane}.Forward",
                        Floor = forward.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                    },
                    new BackfillState
                    {
                        Name = $"OfferingNotices.{lane}.Backfill",
                        Floor = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    }
                );
            await Db.SaveChangesAsync();
        }

        public async Task<DateOnly?> Floor(string name)
        {
            var state = await Db.Set<BackfillState>()
                .AsNoTracking()
                .SingleOrDefaultAsync(s => s.Name == name);
            return state?.Floor is { } floor ? DateOnly.FromDateTime(floor) : null;
        }

        public Task<Equibles.Sec.HostedService.Models.OfferingNoticeSweepResult> Run(
            int maxRequests,
            bool backfill,
            bool linkHeldIssuers = false
        )
        {
            var errorReporter = ErrorReporter();
            var ingester = new CrowdfundingNoticeIngester(
                Edgar,
                new CrowdfundingOfferingRepository(Db),
                errorReporter,
                Substitute.For<ILogger<CrowdfundingNoticeIngester>>()
            );
            IOfferingNoticeLane[] lanes =
            [
                new CrowdfundingNoticeLane(ingester, new CrowdfundingOfferingRepository(Db), Db),
                new FormDNoticeLane(
                    Edgar,
                    new FormDFilingRepository(Db),
                    Db,
                    errorReporter,
                    Substitute.For<ILogger<FormDNoticeLane>>()
                ),
            ];
            var sweep = new OfferingNoticeSweep(
                Edgar,
                new BackfillStateRepository(Db),
                new EquityIssuerRepository(Db),
                lanes,
                new FixedClock(
                    new DateTimeOffset(
                        _latestFinalDay.AddDays(1).ToDateTime(new TimeOnly(15, 0)),
                        TimeSpan.Zero
                    )
                ),
                Substitute.For<ILogger<OfferingNoticeSweep>>()
            );
            return sweep.Run(maxRequests, backfill, linkHeldIssuers, CancellationToken.None);
        }

        public FormDFilingProcessor FormDIssuerFeed()
        {
            var scopeFactory = ServiceScopeSubstitute.Create(
                (typeof(ISecEdgarClient), Edgar),
                (typeof(FormDFilingRepository), new FormDFilingRepository(Db)),
                (typeof(ErrorManager), new ErrorManager(new ErrorRepository(Db)))
            );
            return new FormDFilingProcessor(
                scopeFactory,
                Substitute.For<ILogger<FormDFilingProcessor>>(),
                new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>())
            );
        }

        private ErrorReporter ErrorReporter()
        {
            var scopeFactory = ServiceScopeSubstitute.Create(
                (typeof(ErrorManager), new ErrorManager(new ErrorRepository(Db)))
            );
            return new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>());
        }
    }
}
