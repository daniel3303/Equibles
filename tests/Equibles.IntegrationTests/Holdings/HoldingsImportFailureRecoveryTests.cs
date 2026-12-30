using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class HoldingsImportFailureRecoveryTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly Quarter = new(2026, 6, 30);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Failure_SurvivesNewContext_AndReopensAfterResolution()
    {
        await using (var first = fixture.CreateDbContext())
            await new HoldingsImportFailureRepository(first).Record(
                "original",
                "123",
                Quarter,
                Quarter,
                HoldingsImportFailureReason.IdentityConflict,
                CancellationToken.None
            );
        await using var second = fixture.CreateDbContext();
        var repo = new HoldingsImportFailureRepository(second);
        var row = await repo.GetAll().AsNoTracking().SingleAsync();
        row.ResolvedAt.Should().BeNull();
        row.NextAttemptAt.Should().BeOnOrAfter(row.LastAttemptAt);
        await repo.Resolve("original", CancellationToken.None);
        await repo.Record(
            "original",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        row = await repo.GetAll().AsNoTracking().SingleAsync();
        row.Attempts.Should().Be(2);
        row.ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task Resolution_DoesNotClearAConcurrentNewFailure()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.Record(
            "original",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        var first = await failures.GetAll().AsNoTracking().SingleAsync();
        await failures.Record(
            "original",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.IdentityConflict,
            CancellationToken.None
        );
        await failures.Resolve("original", CancellationToken.None, first.LastAttemptAt);
        (await failures.GetAll().AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_RefusesToOverwriteARetainedAmendmentMissingFromTheSourceResponse(
        bool emptyRestatement
    )
    {
        await using var db = fixture.CreateDbContext();
        var issuer = new Equibles.CommonStocks.Data.Models.EquityIssuer { Name = "Issuer" };
        var holder = new InstitutionalHolder { Cik = "123", Name = "Manager" };
        db.AddRange(issuer, holder);
        if (emptyRestatement)
            db.Add(
                new InstitutionalFiling
                {
                    InstitutionalHolderId = holder.Id,
                    ReportDate = Quarter,
                    FilingDate = new(2026, 9, 1),
                    AccessionNumber = "retained-amendment",
                    FilingType = FilingType.Form13F,
                    IsAmendment = true,
                    PositionCount = 0,
                    DeclaredPositionCount = 1,
                    DeclaredTotalValue = 0,
                }
            );
        else
            db.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = issuer.Id,
                    InstitutionalHolderId = holder.Id,
                    ReportDate = Quarter,
                    FilingDate = new(2026, 9, 1),
                    FilingType = FilingType.Form13F,
                    AccessionNumber = "retained-amendment",
                    Shares = 17,
                }
            );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.Record(
            "original",
            "123",
            new DateOnly(2026, 8, 1),
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, new DateOnly(2026, 8, 1), Arg.Any<DateOnly?>())
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "original",
                        Form = "13F-HR",
                        FilingDate = new(2026, 8, 1),
                        ReportDate = Quarter,
                    },
                }
            );
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            null,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );
        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);
        await ingestion
            .DidNotReceive()
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            );
        (await failures.GetAll().AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        if (emptyRestatement)
            (await db.Set<InstitutionalFiling>().SingleAsync())
                .AccessionNumber.Should()
                .Be("retained-amendment");
        else
            (await db.Set<InstitutionalHolding>().SingleAsync()).Shares.Should().Be(17);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_ReplaysLaterAmendments_AndOnlyResolvesAfterWholeTail(bool complete)
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.Record(
            "original",
            "123",
            new DateOnly(2026, 8, 1),
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        await failures
            .GetAll()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddDays(-1))
            );
        db.Set<ProcessedFiling>().Add(new ProcessedFiling { AccessionNumber = "amendment" });
        await db.SaveChangesAsync();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, new DateOnly(2026, 8, 1), Arg.Any<DateOnly?>())
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "original",
                        Form = "13F-HR",
                        FilingDate = new(2026, 8, 1),
                        ReportDate = Quarter,
                    },
                    new()
                    {
                        AccessionNumber = "amendment",
                        Form = "13F-HR/A",
                        FilingDate = new(2026, 9, 1),
                        ReportDate = Quarter,
                    },
                }
            );
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            null,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        ingestion
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                complete
                    ? new RecoveryReplayResult(2, 2, 0, ["original"], Complete: true)
                    : new RecoveryReplayResult(2, 1, 0, [], Complete: false)
            );
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );
        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);
        await ingestion
            .Received(1)
            .ReplayRecoveryTail(
                Arg.Is<IReadOnlyCollection<EdgarDailyIndexEntry>>(entries =>
                    entries.Count == 2 && entries.Any(e => e.AccessionNumber == "amendment")
                ),
                Arg.Is<IReadOnlySet<string>>(set => set.SetEquals(new[] { "original" })),
                new DateOnly(2020, 1, 1),
                Arg.Any<CancellationToken>()
            );
        var row = await failures.GetAll().AsNoTracking().SingleAsync();
        (row.ResolvedAt != null).Should().Be(complete);
    }

    [Fact]
    public async Task Recovery_ResolvesOnlyThePendingFilingsWhoseLaterTailImported()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        foreach (var (accession, filed) in new[] { ("stuck", 8), ("new", 9) })
            await failures.Record(
                accession,
                "123",
                new DateOnly(2026, filed, 1),
                Quarter,
                HoldingsImportFailureReason.Incomplete,
                CancellationToken.None
            );
        await failures
            .GetAll()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddDays(-1))
            );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, new DateOnly(2026, 8, 1), Arg.Any<DateOnly?>())
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "stuck",
                        Form = "13F-HR",
                        FilingDate = new(2026, 8, 1),
                        ReportDate = Quarter,
                    },
                    new()
                    {
                        AccessionNumber = "new",
                        Form = "13F-HR/A",
                        FilingDate = new(2026, 9, 1),
                        ReportDate = Quarter,
                    },
                }
            );
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            null,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        ingestion
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new RecoveryReplayResult(2, 1, 0, ["new"], Complete: false));
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        rows["new"].ResolvedAt.Should().NotBeNull();
        rows["stuck"].ResolvedAt.Should().BeNull("the older filing still failed");
    }

    // directory: gone (EDGAR removed the filing, resolve it as withdrawn) | published (the index
    // only lags, refuse) | unreachable (refuse, nothing proven). A removed filing whose rows are
    // still published is refused too, under its own message.
    [Theory]
    [InlineData("gone", true, false)]
    [InlineData("gone", false, false)]
    [InlineData("gone", true, true)]
    [InlineData("published", true, false)]
    [InlineData("unreachable", true, false)]
    public async Task Recovery_ResolvesAPendingFilingEdgarRemoved_AndRefusesOneItStillPublishes(
        string directory,
        bool otherPending,
        bool withdrawnWroteRows
    )
    {
        await using var db = fixture.CreateDbContext();
        if (withdrawnWroteRows)
        {
            var issuer = new Equibles.CommonStocks.Data.Models.EquityIssuer { Name = "Issuer" };
            var holder = new InstitutionalHolder { Cik = "123", Name = "Manager" };
            db.AddRange(issuer, holder);
            db.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = issuer.Id,
                    InstitutionalHolderId = holder.Id,
                    ReportDate = Quarter,
                    FilingDate = new(2026, 8, 1),
                    FilingType = FilingType.Form13F,
                    AccessionNumber = "withdrawn",
                    Shares = 17,
                }
            );
            await db.SaveChangesAsync();
        }
        var failures = new HoldingsImportFailureRepository(db);
        await failures.Record(
            "withdrawn",
            "123",
            new DateOnly(2026, 8, 1),
            Quarter,
            HoldingsImportFailureReason.UnreadableSource,
            CancellationToken.None
        );
        if (otherPending)
            await failures.Record(
                "original",
                "123",
                new DateOnly(2026, 8, 2),
                Quarter,
                HoldingsImportFailureReason.Incomplete,
                CancellationToken.None
            );
        await failures
            .GetAll()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddDays(-1))
            );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, new DateOnly(2026, 8, 1), Arg.Any<DateOnly?>())
            .Returns(
                otherPending
                    ? new List<FilingData>
                    {
                        new()
                        {
                            AccessionNumber = "original",
                            Form = "13F-HR",
                            FilingDate = new(2026, 8, 2),
                            ReportDate = Quarter,
                        },
                    }
                    : []
            );
        if (directory == "unreachable")
            edgar
                .FilingExists("123", "withdrawn", Arg.Any<CancellationToken>())
                .Returns<bool>(_ => throw new HttpRequestException("403 Forbidden"));
        else
            edgar
                .FilingExists("123", "withdrawn", Arg.Any<CancellationToken>())
                .Returns(directory == "published");
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            null,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        ingestion
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new RecoveryReplayResult(1, 1, 0, ["original"], Complete: true));
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        var gone = directory == "gone" && !withdrawnWroteRows;
        await ingestion
            .Received(gone && otherPending ? 1 : 0)
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Is<IReadOnlySet<string>>(set => set.SetEquals(new[] { "original" })),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            );
        (rows["withdrawn"].ResolvedAt != null).Should().Be(gone);
        rows["withdrawn"]
            .Reason.Should()
            .Be(
                gone
                    ? HoldingsImportFailureReason.SourceWithdrawn
                    : HoldingsImportFailureReason.UnreadableSource
            );
        if (otherPending)
        {
            (rows["original"].ResolvedAt != null).Should().Be(gone);
            rows["original"].Reason.Should().Be(HoldingsImportFailureReason.Incomplete);
        }
        if (withdrawnWroteRows)
        {
            await edgar
                .DidNotReceive()
                .FilingExists(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
            (await db.Set<InstitutionalHolding>().SingleAsync()).Shares.Should().Be(17);
        }
    }

    // SEC's filing list lags a newly accepted filing by minutes. Only a filing queued within the
    // last hour retries soon; the filer's older pending filing keeps the ordinary cooldown.
    [Fact]
    public async Task Recovery_RetriesSoonOnlyTheFreshFilingSecsListDoesNotCarryYet()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await failures.EnqueueRecovery("stale", "123", today.AddDays(-3), CancellationToken.None);
        await failures
            .GetAll()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, DateTime.UtcNow.AddDays(-3))
            );
        await failures.EnqueueRecovery("fresh", "123", today, CancellationToken.None);
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns([]);
        edgar.FilingExists("123", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            Substitute.For<Realtime13FIngestionService>(
                edgar,
                new Filing13FXmlParser(),
                new Realtime13FArchiveBuilder(),
                null,
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<Realtime13FIngestionService>>()
            ),
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        rows.Values.Should().OnlyContain(row => row.ResolvedAt == null);
        rows["fresh"]
            .NextAttemptAt.Should()
            .BeCloseTo(
                DateTime.UtcNow + HoldingsImportRecoveryService.ListingLagRetry,
                TimeSpan.FromMinutes(1)
            );
        rows["stale"].NextAttemptAt.Should().BeAfter(DateTime.UtcNow.AddHours(5));
    }

    // A 13F accepted after 17:30 ET is dated the next business day: queued from the feed that
    // evening, it must import then, not wait for its filing date to arrive.
    [Fact]
    public async Task Recovery_ImportsAFilingDatedAfterToday()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await failures.EnqueueRecovery("evening", "123", today, CancellationToken.None);
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns(call =>
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "evening",
                        Form = "13F-HR",
                        FilingDate = today.AddDays(3),
                        ReportDate = Quarter,
                    },
                }
                    .Where(filing =>
                        call.ArgAt<DateOnly?>(3) is not { } toDate || filing.FilingDate <= toDate
                    )
                    .ToList()
            );
        edgar.FilingExists("123", "evening", Arg.Any<CancellationToken>()).Returns(true);
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            null,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        ingestion
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new RecoveryReplayResult(1, 1, 0, ["evening"], Complete: true));
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        await ingestion
            .Received(1)
            .ReplayRecoveryTail(
                Arg.Is<IReadOnlyCollection<EdgarDailyIndexEntry>>(entries =>
                    entries.Single().AccessionNumber == "evening"
                ),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            );
        (await failures.GetAll().AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
    }

    // A resolved row that keeps its failure reason means the filing's holdings were written; every
    // row closed without a write names the source proof instead.
    [Fact]
    public async Task Recovery_NamesTheSourceProofOfEveryRowItClosesWithoutAWrite()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var filed = new DateOnly(2026, 8, 1);
        foreach (var accession in new[] { "old", "written", "placeholder", "withheld" })
            await failures.Record(
                accession,
                "123",
                filed,
                accession == "old" ? new DateOnly(2019, 3, 31) : Quarter,
                HoldingsImportFailureReason.Incomplete,
                CancellationToken.None
            );
        await failures
            .GetAll()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddDays(-1))
            );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, filed, Arg.Any<DateOnly?>())
            .Returns(
                new[] { "old", "written", "placeholder", "withheld" }
                    .Select(accession => new FilingData
                    {
                        AccessionNumber = accession,
                        Form = "13F-HR",
                        FilingDate = filed,
                        ReportDate = accession == "old" ? new DateOnly(2019, 3, 31) : Quarter,
                    })
                    .ToList()
            );
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            null,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        ingestion
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new RecoveryReplayResult(3, 3, 0, ["written", "placeholder", "withheld"], true)
                {
                    ClosedWithoutRows = new Dictionary<string, HoldingsImportFailureReason>
                    {
                        ["placeholder"] = HoldingsImportFailureReason.NoTrackedPositions,
                        ["withheld"] = HoldingsImportFailureReason.ConfidentialTreatment,
                    },
                }
            );
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        rows.Values.Should().OnlyContain(row => row.ResolvedAt != null);
        rows["old"].Reason.Should().Be(HoldingsImportFailureReason.OutsideHistoryWindow);
        rows["written"].Reason.Should().Be(HoldingsImportFailureReason.Incomplete);
        rows["placeholder"].Reason.Should().Be(HoldingsImportFailureReason.NoTrackedPositions);
        rows["withheld"].Reason.Should().Be(HoldingsImportFailureReason.ConfidentialTreatment);
    }

    [Fact]
    public async Task Coverage_ReportsFailuresEvenWhenArchiveIsProcessed()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new ProcessedDataSet
            {
                FileName = "01jun2026-31aug2026_form13f.zip",
                ParserVersion = ProcessedDataSet.CurrentParserVersion,
            }
        );
        db.Add(
            new RealtimeSweepState
            {
                WorkerName = "Holdings13FRealtime",
                SweptThrough = DateOnly.FromDateTime(DateTime.UtcNow),
            }
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.Record(
            "original",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.IdentityConflict,
            CancellationToken.None
        );
        var coverage = new HoldingsImportCoverage(
            failures,
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsCusipRescanRepository(db)
        );
        (await coverage.GetIncompleteReason(Quarter)).Should().Contain("not finished importing");
        await failures.Resolve("original", CancellationToken.None);
        (await coverage.GetIncompleteReason(Quarter)).Should().BeNull();
    }

    [Fact]
    public async Task Coverage_CountsAnUndatedFailureOnlyForQuartersEndingBeforeItsFiling()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new RealtimeSweepState
            {
                WorkerName = "Holdings13FRealtime",
                SweptThrough = DateOnly.FromDateTime(DateTime.UtcNow),
            }
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.Record(
            "undated",
            "123",
            Quarter.AddDays(30),
            null,
            HoldingsImportFailureReason.UnreadableSource,
            CancellationToken.None
        );
        var coverage = new HoldingsImportCoverage(
            failures,
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsCusipRescanRepository(db)
        );

        (await coverage.GetIncompleteReason(Quarter)).Should().Contain("not finished importing");
        (await coverage.GetIncompleteReason(new DateOnly(2026, 9, 30))).Should().BeNull();
        (await coverage.GetIncompleteReason(default)).Should().Contain("not finished importing");
        await failures.Record(
            "undated-unfiled",
            "456",
            default,
            null,
            HoldingsImportFailureReason.UnreadableSource,
            CancellationToken.None
        );
        (await coverage.GetIncompleteReason(new DateOnly(2026, 9, 30)))
            .Should()
            .Contain("not finished importing");
    }

    [Fact]
    public async Task Recovery_TakesAFilingNotYetStoredBeforeTheStoredReplays()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        for (var i = 0; i < 12; i++)
            await failures.EnqueueRecovery(
                $"stored-{i}",
                $"{100 + i}",
                new DateOnly(2026, 8, 1),
                CancellationToken.None,
                supersedesActiveAttempt: true,
                reason: HoldingsImportFailureReason.StoredReplay
            );
        // Queued last, so the oldest-first order alone would leave it behind twelve replays.
        await failures.EnqueueRecovery(
            "filed-today",
            "999",
            new DateOnly(2026, 11, 16),
            CancellationToken.None
        );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings(Arg.Any<string>(), null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns([]);
        edgar
            .FilingExists(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            Substitute.For<Realtime13FIngestionService>(
                edgar,
                new Filing13FXmlParser(),
                new Realtime13FArchiveBuilder(),
                null,
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<Realtime13FIngestionService>>()
            ),
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        await edgar
            .Received(1)
            .GetCompanyFilings("999", null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>());
        (
            await failures
                .GetAll()
                .CountAsync(row =>
                    row.Reason == HoldingsImportFailureReason.StoredReplay
                    && row.NextAttemptAt <= DateTime.UtcNow
                )
        )
            .Should()
            .Be(3);
    }

    [Fact]
    public async Task Recovery_StartsTheTailAtARewoundSweepCursor()
    {
        var rewound = new DateOnly(2026, 9, 1);
        var filedToday = new DateOnly(2026, 11, 16);
        await using var db = fixture.CreateDbContext();
        db.Add(
            new RealtimeSweepState { WorkerName = "Holdings13FRealtime", SweptThrough = rewound }
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.EnqueueRecovery("restatement", "123", filedToday, CancellationToken.None);
        var edgar = Substitute.For<ISecEdgarClient>();
        // The original's ledger row went with the rewind, so the sweep still owes its re-import.
        edgar
            .GetCompanyFilings("123", null, rewound, Arg.Any<DateOnly?>())
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "original",
                        Form = "13F-HR",
                        FilingDate = new(2026, 11, 10),
                        ReportDate = new(2026, 9, 30),
                    },
                    new()
                    {
                        AccessionNumber = "restatement",
                        Form = "13F-HR/A",
                        FilingDate = filedToday,
                        ReportDate = new(2026, 9, 30),
                    },
                }
            );
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            null,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        ingestion
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new RecoveryReplayResult(2, 2, 0, ["restatement"], Complete: true));
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        await ingestion
            .Received(1)
            .ReplayRecoveryTail(
                Arg.Is<IReadOnlyCollection<EdgarDailyIndexEntry>>(entries =>
                    entries
                        .Select(e => e.AccessionNumber)
                        .SequenceEqual(new[] { "original", "restatement" })
                ),
                Arg.Is<IReadOnlySet<string>>(set => set.SetEquals(new[] { "restatement" })),
                new DateOnly(2020, 1, 1),
                Arg.Any<CancellationToken>()
            );
        (await failures.GetAll().AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Recovery_StartsTheTailAtTheSweepsTrailingDaysWhenItsCursorIsNewer()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var db = fixture.CreateDbContext();
        // A rewind this shallow leaves the cursor inside the days the sweep reads again anyway.
        db.Add(
            new RealtimeSweepState
            {
                WorkerName = "Holdings13FRealtime",
                SweptThrough = today.AddDays(-3),
            }
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.EnqueueRecovery("restatement", "123", today, CancellationToken.None);
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns(new List<FilingData>());
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            Substitute.For<Realtime13FIngestionService>(
                edgar,
                new Filing13FXmlParser(),
                new Realtime13FArchiveBuilder(),
                null,
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<Realtime13FIngestionService>>()
            ),
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        await edgar
            .Received(1)
            .GetCompanyFilings("123", null, today.AddDays(-14), Arg.Any<DateOnly?>());
    }

    [Fact]
    public async Task RestateStoredReplays_MovesOnlyPendingRecoveriesWhoseFilingIsStored()
    {
        Equibles.CommonStocks.Data.Models.EquityIssuer stock =
            Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "HELD", Name: "Held stock");
        var holder = new InstitutionalHolder { Cik = "123", Name = "Filer" };
        await using var db = fixture.CreateDbContext();
        db.AddRange(stock, holder);
        db.Add(
            new InstitutionalHolding
            {
                EquityIssuerId = stock.Id,
                InstitutionalHolderId = holder.Id,
                ReportDate = Quarter,
                FilingDate = Quarter.AddDays(30),
                FilingType = FilingType.Form13F,
                Shares = 100,
                Value = 1000,
                AccessionNumber = "stored",
                ShareType = ShareType.Shares,
            }
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        // Queued by a release that gave every recovery the same reason.
        foreach (var accession in new[] { "stored", "unstored" })
            await failures.EnqueueRecovery(
                accession,
                "123",
                Quarter.AddDays(30),
                CancellationToken.None
            );

        (await failures.RestateStoredReplays(CancellationToken.None)).Should().Be(1);

        (await failures.GetAll().AsNoTracking().ToListAsync())
            .Select(row => (row.AccessionNumber, row.Reason))
            .Should()
            .BeEquivalentTo([
                ("stored", HoldingsImportFailureReason.StoredReplay),
                ("unstored", HoldingsImportFailureReason.PendingRecovery),
            ]);
        (await failures.GetWithheld().Select(row => row.AccessionNumber).ToListAsync())
            .Should()
            .Equal("unstored");
    }

    [Fact]
    public async Task Coverage_LeavesOutStoredFilingsAwaitingReplay()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new RealtimeSweepState
            {
                WorkerName = HoldingsImportCoverage.SweepWorkerName,
                SweptThrough = DateOnly.FromDateTime(DateTime.UtcNow),
            }
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.EnqueueRecovery(
            "stored",
            "123",
            Quarter.AddDays(30),
            CancellationToken.None,
            supersedesActiveAttempt: true,
            reason: HoldingsImportFailureReason.StoredReplay
        );
        var coverage = new HoldingsImportCoverage(
            failures,
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsCusipRescanRepository(db)
        );

        (await coverage.GetIncompleteReason(Quarter)).Should().BeNull();

        await failures.EnqueueRecovery(
            "unstored",
            "456",
            Quarter.AddDays(30),
            CancellationToken.None
        );
        (await coverage.GetIncompleteReason(Quarter)).Should().Contain("not finished importing");
    }

    [Fact]
    public async Task Coverage_ReadsRecentFilingsFromDiscoveryWhileTheSweepIsRewound()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var db = fixture.CreateDbContext();
        db.Add(
            new RealtimeSweepState
            {
                WorkerName = HoldingsImportCoverage.SweepWorkerName,
                SweptThrough = today.AddDays(-60),
            }
        );
        await db.SaveChangesAsync();
        var coverage = new HoldingsImportCoverage(
            new HoldingsImportFailureRepository(db),
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsCusipRescanRepository(db)
        );

        (await coverage.GetIncompleteReason(Quarter)).Should().Contain("Recent SEC filings");

        db.Add(
            new RealtimeSweepState
            {
                WorkerName = HoldingsImportCoverage.DiscoveryWorkerName,
                SweptThrough = today,
            }
        );
        await db.SaveChangesAsync();
        (await coverage.GetIncompleteReason(Quarter)).Should().BeNull();
    }

    [Fact]
    public void CikJitterMultiplier_IsDeterministicAndLengthenOnly()
    {
        var stripped = HoldingsImportFailureRepository.CikJitterMultiplier("123");
        var padded = HoldingsImportFailureRepository.CikJitterMultiplier("0000000123");
        stripped.Should().Be(padded);
        stripped.Should().BeInRange(1.0, 1.10);

        var distinctMultipliers = Enumerable
            .Range(1000, 50)
            .Select(cik => HoldingsImportFailureRepository.CikJitterMultiplier(cik.ToString()))
            .Distinct()
            .ToList();
        distinctMultipliers.Should().OnlyContain(m => m >= 1.0 && m <= 1.10);
        distinctMultipliers.Count.Should().BeGreaterThan(10);
    }

    [Fact]
    public async Task Defer_UsesEpisodeAgeLadderWithCikJitter_IncludingZeroAttemptOmittedRows()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var now = DateTime.UtcNow;
        var cases = new[]
        {
            (Accession: "age-2h", Age: TimeSpan.FromHours(2), BaseDelay: TimeSpan.FromHours(6)),
            (Accession: "age-25h", Age: TimeSpan.FromHours(25), BaseDelay: TimeSpan.FromHours(24)),
            (Accession: "age-8d", Age: TimeSpan.FromDays(8), BaseDelay: TimeSpan.FromHours(72)),
            (Accession: "age-31d", Age: TimeSpan.FromDays(31), BaseDelay: TimeSpan.FromDays(7)),
        };
        foreach (var item in cases)
        {
            await failures.EnqueueRecovery(item.Accession, "123", Quarter, CancellationToken.None);
            var firstFailedAt = now - item.Age;
            await failures
                .GetAll()
                .Where(row => row.AccessionNumber == item.Accession)
                .ExecuteUpdateAsync(setters =>
                    setters
                        .SetProperty(row => row.FirstFailedAt, firstFailedAt)
                        .SetProperty(row => row.NextAttemptAt, now.AddMinutes(-5))
                );
        }

        await failures.Defer("123", now, CancellationToken.None);

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        foreach (var item in cases)
        {
            rows[item.Accession].Attempts.Should().Be(0);
            var expected =
                now + HoldingsImportFailureRepository.ComputeBackoffDelay(item.Age, "123");
            rows[item.Accession]
                .NextAttemptAt.Should()
                .BeCloseTo(expected, TimeSpan.FromSeconds(2));
            rows[item.Accession].NextAttemptAt.Should().BeOnOrAfter(now + item.BaseDelay);
        }
    }

    [Fact]
    public async Task Defer_SkipsFutureSiblingsAndFreshDiscoveries_AndNeverShortensLaterBackoff()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var now = DateTime.UtcNow;
        var futureSiblingAt = now.AddDays(5);
        var freshDiscoveryAt = now.AddMinutes(1);
        foreach (var accession in new[] { "due", "future-sibling", "fresh-discovery" })
            await failures.EnqueueRecovery(accession, "123", Quarter, CancellationToken.None);
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "due")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, now.AddDays(-2))
                    .SetProperty(r => r.NextAttemptAt, now.AddMinutes(-1))
            );
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "future-sibling")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, now.AddDays(-2))
                    .SetProperty(r => r.NextAttemptAt, futureSiblingAt)
            );
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "fresh-discovery")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, freshDiscoveryAt)
                    .SetProperty(r => r.NextAttemptAt, freshDiscoveryAt)
            );

        await failures.Defer("123", now, CancellationToken.None);

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        rows["due"]
            .NextAttemptAt.Should()
            .BeCloseTo(
                now
                    + HoldingsImportFailureRepository.ComputeBackoffDelay(
                        TimeSpan.FromDays(2),
                        "123"
                    ),
                TimeSpan.FromSeconds(2)
            );
        rows["future-sibling"]
            .NextAttemptAt.Should()
            .BeCloseTo(futureSiblingAt, TimeSpan.FromMilliseconds(10));
        rows["fresh-discovery"]
            .NextAttemptAt.Should()
            .BeCloseTo(freshDiscoveryAt, TimeSpan.FromMilliseconds(10));
    }

    [Fact]
    public async Task Record_OnUnresolvedConflict_UsesEpisodeAgeAndNeverShortensExistingNextAttemptAt()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var now = DateTime.UtcNow;
        var tenDaysAgo = now.AddDays(-10);
        var farFuture = now.AddDays(5);

        await failures.Record(
            "aged-due",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        await failures.Record(
            "aged-future",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "aged-due")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, tenDaysAgo)
                    .SetProperty(r => r.NextAttemptAt, now.AddMinutes(-5))
            );
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "aged-future")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, tenDaysAgo)
                    .SetProperty(r => r.NextAttemptAt, farFuture)
            );

        await failures.Record(
            "aged-due",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.ImportFailed,
            CancellationToken.None
        );
        await failures.Record(
            "aged-future",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.ImportFailed,
            CancellationToken.None
        );

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        rows["aged-due"].Attempts.Should().Be(2);
        rows["aged-due"].FirstFailedAt.Should().BeCloseTo(tenDaysAgo, TimeSpan.FromSeconds(1));
        rows["aged-due"]
            .NextAttemptAt.Should()
            .BeCloseTo(
                DateTime.UtcNow
                    + HoldingsImportFailureRepository.ComputeBackoffDelay(
                        TimeSpan.FromDays(10),
                        "123"
                    ),
                TimeSpan.FromSeconds(5)
            );

        rows["aged-future"].Attempts.Should().Be(2);
        rows["aged-future"].FirstFailedAt.Should().BeCloseTo(tenDaysAgo, TimeSpan.FromSeconds(1));
        rows["aged-future"]
            .NextAttemptAt.Should()
            .BeCloseTo(farFuture, TimeSpan.FromMilliseconds(10));
    }

    [Fact]
    public async Task Reopen_ResetsFirstFailedAtToNow_WhilePreservingLifetimeAttempts()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var fortyDaysAgo = DateTime.UtcNow.AddDays(-40);

        // Reopen via Record resets FirstFailedAt and starts a fresh 6h episode while incrementing lifetime Attempts.
        await failures.Record(
            "reopen-record",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "reopen-record")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, fortyDaysAgo)
                    .SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddDays(6))
            );
        await failures.Resolve("reopen-record", CancellationToken.None);
        await failures.Record(
            "reopen-record",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.ImportFailed,
            CancellationToken.None
        );

        // Reopen via EnqueueRecovery resets FirstFailedAt and schedules immediately while preserving lifetime Attempts.
        await failures.Record(
            "reopen-enqueue",
            "123",
            Quarter,
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "reopen-enqueue")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, fortyDaysAgo).SetProperty(r => r.Attempts, 3)
            );
        await failures.Resolve("reopen-enqueue", CancellationToken.None);
        var reopened = await failures.EnqueueRecovery(
            "reopen-enqueue",
            "123",
            Quarter,
            CancellationToken.None
        );
        reopened.Should().Be(1);

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        var now = DateTime.UtcNow;
        rows["reopen-record"].Attempts.Should().Be(2);
        rows["reopen-record"].ResolvedAt.Should().BeNull();
        rows["reopen-record"].FirstFailedAt.Should().BeCloseTo(now, TimeSpan.FromSeconds(5));
        rows["reopen-record"]
            .NextAttemptAt.Should()
            .BeCloseTo(
                now + HoldingsImportFailureRepository.ComputeBackoffDelay(TimeSpan.Zero, "123"),
                TimeSpan.FromSeconds(5)
            );

        rows["reopen-enqueue"].Attempts.Should().Be(3);
        rows["reopen-enqueue"].ResolvedAt.Should().BeNull();
        rows["reopen-enqueue"].FirstFailedAt.Should().BeCloseTo(now, TimeSpan.FromSeconds(5));
        rows["reopen-enqueue"].NextAttemptAt.Should().BeCloseTo(now, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RetrySoon_ShortensDeferredFreshRowWithinOneHour_AndLeavesOlderRowDeferred()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var now = DateTime.UtcNow;
        await failures.EnqueueRecovery("fresh", "123", Quarter, CancellationToken.None);
        await failures.EnqueueRecovery("older", "123", Quarter, CancellationToken.None);
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "fresh")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, now.AddMinutes(-10))
                    .SetProperty(r => r.NextAttemptAt, now.AddMinutes(-1))
            );
        await failures
            .GetAll()
            .Where(r => r.AccessionNumber == "older")
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FirstFailedAt, now.AddHours(-2))
                    .SetProperty(r => r.NextAttemptAt, now.AddMinutes(-1))
            );

        await failures.Defer("123", now, CancellationToken.None);
        var soon = now + HoldingsImportRecoveryService.ListingLagRetry;
        var retried = await failures.RetrySoon(
            "123",
            now - HoldingsImportRecoveryService.ListingLagWindow,
            soon,
            CancellationToken.None
        );

        retried.Should().Be(1);
        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        rows["fresh"].NextAttemptAt.Should().BeCloseTo(soon, TimeSpan.FromSeconds(1));
        rows["older"].NextAttemptAt.Should().BeAfter(now.AddHours(5));
    }

    [Fact]
    public async Task Recovery_ResolvesOutOfScopePendingRowEvenWhenAnotherBookFails()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var filed = new DateOnly(2026, 8, 1);
        await failures.Record(
            "old",
            "123",
            filed,
            new DateOnly(2019, 3, 31),
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        await failures.Record(
            "broken",
            "123",
            filed,
            Quarter,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
        await failures
            .GetAll()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddDays(-1))
            );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("123", null, filed, Arg.Any<DateOnly?>())
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "old",
                        Form = "13F-HR",
                        FilingDate = filed,
                        ReportDate = new(2019, 3, 31),
                    },
                    new()
                    {
                        AccessionNumber = "broken",
                        Form = "13F-HR",
                        FilingDate = filed,
                        ReportDate = Quarter,
                    },
                }
            );
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            null,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        ingestion
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new RecoveryReplayResult(1, 0, 0, [], Complete: false));
        var recovery = new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );

        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

        var rows = await failures.GetAll().AsNoTracking().ToDictionaryAsync(r => r.AccessionNumber);
        rows["old"].ResolvedAt.Should().NotBeNull();
        rows["old"].Reason.Should().Be(HoldingsImportFailureReason.OutsideHistoryWindow);
        rows["broken"].ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task Recovery_EndToEnd_ReplaysOnlySameQuarterAndSkipsUnrelatedProcessedQuarters()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc",
            Cik: "0000320193",
            Cusip: "037833100"
        );
        var holder = new InstitutionalHolder { Cik = "1067983", Name = "BIG FUND" };
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(issuer, holder);
            // Q1 original already has a stored holding (e.g. StoredReplay), so the neighbour guard
            // does not need to dirty Q2.
            seed.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = issuer.Id,
                    InstitutionalHolderId = holder.Id,
                    ReportDate = q1,
                    FilingDate = new DateOnly(2026, 5, 1),
                    FilingType = FilingType.Form13F,
                    AccessionNumber = "0001067983-26-000001",
                    Shares = 1000,
                    Value = 100_000,
                    ShareType = ShareType.Shares,
                    Cusip = "037833100",
                }
            );
            seed.AddRange(
                new ProcessedFiling { AccessionNumber = "0001067983-26-000002" },
                new ProcessedFiling { AccessionNumber = "0001067983-26-000003" },
                new ProcessedFiling { AccessionNumber = "0001067983-26-000004" }
            );
            await seed.SaveChangesAsync();
            await new HoldingsImportFailureRepository(seed).EnqueueRecovery(
                "0001067983-26-000001",
                "1067983",
                new DateOnly(2026, 5, 1),
                CancellationToken.None,
                reason: HoldingsImportFailureReason.StoredReplay
            );
        }

        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("1067983", null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "0001067983-26-000001",
                        Form = "13F-HR",
                        FilingDate = new(2026, 5, 1),
                        ReportDate = q1,
                    },
                    new()
                    {
                        AccessionNumber = "0001067983-26-000002",
                        Form = "13F-HR",
                        FilingDate = new(2026, 8, 1),
                        ReportDate = q2,
                    },
                    new()
                    {
                        AccessionNumber = "0001067983-26-000003",
                        Form = "13F-HR/A",
                        FilingDate = new(2026, 8, 15),
                        ReportDate = q1,
                    },
                    new()
                    {
                        AccessionNumber = "0001067983-26-000004",
                        Form = "13F-HR",
                        FilingDate = new(2026, 11, 1),
                        ReportDate = q3,
                    },
                }
            );
        edgar
            .GetFilingArtifactNames("1067983", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(["primary_doc.xml", "infotable.xml"]);
        edgar
            .GetDocumentFileBytes(
                "1067983",
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var accession = call.ArgAt<string>(1);
                var file = call.ArgAt<string>(2);
                var isAmendment = accession == "0001067983-26-000003";
                var xml = file.Equals("primary_doc.xml", StringComparison.OrdinalIgnoreCase)
                    ? $"""
                        <edgarSubmission xmlns="http://www.sec.gov/edgar/thirteenffiler">
                          <headerData><filerInfo><filer><credentials><cik>0001067983</cik></credentials></filer></filerInfo></headerData>
                          <formData><coverPage>
                            <reportCalendarOrQuarter>03-31-2026</reportCalendarOrQuarter>
                            <isAmendment>{(isAmendment ? "true" : "false")}</isAmendment>
                            {(
                            isAmendment
                                ? "<amendmentInfo><amendmentType>RESTATEMENT</amendmentType></amendmentInfo>"
                                : ""
                        )}
                            <filingManager><name>BIG FUND</name></filingManager>
                            <form13FFileNumber>028-1</form13FFileNumber>
                          </coverPage></formData>
                        </edgarSubmission>
                        """
                    : $"""
                        <informationTable xmlns="http://www.sec.gov/edgar/document/thirteenf/informationtable">
                          <infoTable>
                            <nameOfIssuer>APPLE INC</nameOfIssuer><titleOfClass>COM</titleOfClass>
                            <cusip>037833100</cusip><value>{(
                            isAmendment ? 200_000 : 100_000
                        )}</value>
                            <shrsOrPrnAmt><sshPrnamt>{(
                            isAmendment ? 2000 : 1000
                        )}</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
                            <investmentDiscretion>SOLE</investmentDiscretion>
                            <votingAuthority><Sole>{(
                            isAmendment ? 2000 : 1000
                        )}</Sole><Shared>0</Shared><None>0</None></votingAuthority>
                          </infoTable>
                        </informationTable>
                        """;
                return Encoding.UTF8.GetBytes(xml);
            });

        var contexts = new List<EquiblesFinancialDbContext>();
        try
        {
            var scopeFactory = Substitute.For<IServiceScopeFactory>();
            scopeFactory
                .CreateScope()
                .Returns(_ =>
                {
                    var ctx = fixture.CreateDbContext();
                    contexts.Add(ctx);
                    var sp = Substitute.For<IServiceProvider>();
                    sp.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
                    sp.GetService(typeof(EquityIssuerRepository))
                        .Returns(new EquityIssuerRepository(ctx));
                    sp.GetService(typeof(InstitutionalHolderRepository))
                        .Returns(new InstitutionalHolderRepository(ctx));
                    sp.GetService(typeof(InstitutionalHoldingRepository))
                        .Returns(new InstitutionalHoldingRepository(ctx));
                    sp.GetService(typeof(ProcessedFilingRepository))
                        .Returns(new ProcessedFilingRepository(ctx));
                    sp.GetService(typeof(HoldingsImportFailureRepository))
                        .Returns(new HoldingsImportFailureRepository(ctx));
                    var scope = Substitute.For<IServiceScope>();
                    scope.ServiceProvider.Returns(sp);
                    return scope;
                });
            var prices = Substitute.For<IStockPriceProvider>();
            prices
                .GetClosingPrices(
                    Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    var dict = new Dictionary<(Guid, string, DateOnly), decimal>();
                    foreach (
                        var (id, ticker, date) in call.ArgAt<IEnumerable<(Guid, string, DateOnly)>>(
                            0
                        )
                    )
                        dict[(id, ticker, date)] = 100m;
                    return Task.FromResult(dict);
                });
            var importService = new HoldingsImportService(
                scopeFactory,
                Substitute.For<ILogger<HoldingsImportService>>(),
                Options.Create(new WorkerOptions()),
                prices,
                Substitute.For<MassTransit.IBus>()
            );
            var ingestion = new Realtime13FIngestionService(
                edgar,
                new Filing13FXmlParser(),
                new Realtime13FArchiveBuilder(),
                importService,
                scopeFactory,
                Substitute.For<ILogger<Realtime13FIngestionService>>()
            );

            await using var db = fixture.CreateDbContext();
            var recovery = new HoldingsImportRecoveryService(
                new HoldingsImportFailureRepository(db),
                new InstitutionalHoldingRepository(db),
                new RealtimeSweepStateRepository(db),
                edgar,
                ingestion,
                Substitute.For<ILogger<HoldingsImportRecoveryService>>()
            );

            await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

            await edgar
                .Received(1)
                .GetFilingArtifactNames(
                    "1067983",
                    "0001067983-26-000001",
                    Arg.Any<CancellationToken>()
                );
            await edgar
                .Received(1)
                .GetFilingArtifactNames(
                    "1067983",
                    "0001067983-26-000003",
                    Arg.Any<CancellationToken>()
                );
            await edgar
                .DidNotReceive()
                .GetFilingArtifactNames(
                    "1067983",
                    "0001067983-26-000002",
                    Arg.Any<CancellationToken>()
                );
            await edgar
                .DidNotReceive()
                .GetFilingArtifactNames(
                    "1067983",
                    "0001067983-26-000004",
                    Arg.Any<CancellationToken>()
                );

            var failureRows = await db.Set<HoldingsImportFailure>()
                .AsNoTracking()
                .ToDictionaryAsync(r => r.AccessionNumber);
            failureRows.Values.Should().OnlyContain(r => r.ResolvedAt != null);
            failureRows.Should().ContainKey("0001067983-26-000001");
            var holding = await db.Set<InstitutionalHolding>().AsNoTracking().SingleAsync();
            holding.AccessionNumber.Should().Be("0001067983-26-000003");
            holding.Shares.Should().Be(2000);
        }
        finally
        {
            foreach (var ctx in contexts)
                ctx.Dispose();
        }
    }

    [Fact]
    public async Task Recovery_InterruptedAfterNeighbourOriginalOverwritesAmendment_RestoresAmendmentOnResumeAndResolvesObligations()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc",
            Cik: "0000320193",
            Cusip: "037833100"
        );
        var holder = new InstitutionalHolder { Cik = "1067983", Name = "BIG FUND" };
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(issuer, holder);
            // Q2 amendment is already published (5000 shares); Q1 is unstored and pending.
            seed.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = issuer.Id,
                    InstitutionalHolderId = holder.Id,
                    ReportDate = q2,
                    FilingDate = new DateOnly(2026, 8, 20),
                    FilingType = FilingType.Form13F,
                    AccessionNumber = "0001067983-26-000103",
                    Shares = 5000,
                    Value = 500_000,
                    ShareType = ShareType.Shares,
                    Cusip = "037833100",
                    IsAmendment = true,
                }
            );
            seed.AddRange(
                new ProcessedFiling { AccessionNumber = "0001067983-26-000102" },
                new ProcessedFiling { AccessionNumber = "0001067983-26-000103" },
                new ProcessedFiling { AccessionNumber = "0001067983-26-000104" }
            );
            await seed.SaveChangesAsync();
            await new HoldingsImportFailureRepository(seed).EnqueueRecovery(
                "0001067983-26-000101",
                "1067983",
                new DateOnly(2026, 5, 1),
                CancellationToken.None
            );
        }

        var interruptQ2Amendment = true;
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("1067983", null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "0001067983-26-000101",
                        Form = "13F-HR",
                        FilingDate = new(2026, 5, 1),
                        ReportDate = q1,
                    },
                    new()
                    {
                        AccessionNumber = "0001067983-26-000102",
                        Form = "13F-HR",
                        FilingDate = new(2026, 8, 1),
                        ReportDate = q2,
                    },
                    new()
                    {
                        AccessionNumber = "0001067983-26-000103",
                        Form = "13F-HR/A",
                        FilingDate = new(2026, 8, 20),
                        ReportDate = q2,
                    },
                    new()
                    {
                        AccessionNumber = "0001067983-26-000104",
                        Form = "13F-HR",
                        FilingDate = new(2026, 11, 1),
                        ReportDate = q3,
                    },
                }
            );
        edgar
            .GetFilingArtifactNames("1067983", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var accession = call.ArgAt<string>(1);
                if (accession == "0001067983-26-000103" && interruptQ2Amendment)
                    throw new OperationCanceledException();
                return new List<string> { "primary_doc.xml", "infotable.xml" };
            });
        edgar
            .GetDocumentFileBytes(
                "1067983",
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var accession = call.ArgAt<string>(1);
                var file = call.ArgAt<string>(2);
                var (period, isAmendment, shares) = accession switch
                {
                    "0001067983-26-000101" => ("03-31-2026", false, 800),
                    "0001067983-26-000102" => ("06-30-2026", false, 1000),
                    "0001067983-26-000103" => ("06-30-2026", true, 5000),
                    _ => ("09-30-2026", false, 9000),
                };
                var xml = file.Equals("primary_doc.xml", StringComparison.OrdinalIgnoreCase)
                    ? BuildCoverXml("0001067983", period, isAmendment)
                    : BuildInfoTableXml(shares);
                return Encoding.UTF8.GetBytes(xml);
            });

        var contexts = new List<EquiblesFinancialDbContext>();
        try
        {
            var (recoveryFactory, _) = BuildRealRecovery(edgar, contexts);
            await using (var db1 = fixture.CreateDbContext())
            {
                var act = () =>
                    recoveryFactory(db1).Recover(new DateOnly(2020, 1, 1), CancellationToken.None);
                await act.Should().ThrowAsync<OperationCanceledException>();
            }

            await using (var mid = fixture.CreateDbContext())
            {
                // Q2-orig already overwrote Q2-amend, and Q1 is now stored in InstitutionalHolding.
                var q2Holding = await mid.Set<InstitutionalHolding>()
                    .AsNoTracking()
                    .SingleAsync(h => h.ReportDate == q2);
                q2Holding.Shares.Should().Be(1000);
                (
                    await mid.Set<InstitutionalHolding>()
                        .AsNoTracking()
                        .AnyAsync(h => h.AccessionNumber == "0001067983-26-000101")
                )
                    .Should()
                    .BeTrue();

                // Q2-amend was durably persisted as StoredReplay (leaving GetWithheld clean) and Q3 was not.
                var midFailures = await mid.Set<HoldingsImportFailure>()
                    .AsNoTracking()
                    .ToDictionaryAsync(r => r.AccessionNumber);
                midFailures.Should().ContainKey("0001067983-26-000103");
                midFailures["0001067983-26-000103"]
                    .Reason.Should()
                    .Be(HoldingsImportFailureReason.StoredReplay);
                midFailures["0001067983-26-000103"].ResolvedAt.Should().BeNull();
                midFailures.Should().NotContainKey("0001067983-26-000104");
                var withheld = await new HoldingsImportFailureRepository(mid)
                    .GetWithheld()
                    .Select(r => r.AccessionNumber)
                    .ToListAsync();
                withheld.Should().NotContain("0001067983-26-000103");

                // Make rows due again for the resumed cycle.
                await mid.Set<HoldingsImportFailure>()
                    .ExecuteUpdateAsync(s =>
                        s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddMinutes(-1))
                    );
            }

            interruptQ2Amendment = false;
            await using (var db2 = fixture.CreateDbContext())
                await recoveryFactory(db2)
                    .Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var restoredQ2 = await verify
                .Set<InstitutionalHolding>()
                .AsNoTracking()
                .SingleAsync(h => h.ReportDate == q2);
            restoredQ2.AccessionNumber.Should().Be("0001067983-26-000103");
            restoredQ2.Shares.Should().Be(5000);
            var finalRows = await verify.Set<HoldingsImportFailure>().AsNoTracking().ToListAsync();
            finalRows.Should().OnlyContain(r => r.ResolvedAt != null);
            await edgar
                .DidNotReceive()
                .GetFilingArtifactNames(
                    "1067983",
                    "0001067983-26-000104",
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            foreach (var ctx in contexts)
                ctx.Dispose();
        }
    }

    [Fact]
    public async Task Recovery_InterruptedAfterVacatedDateWrite_PersistsAndRestoresVacatedBookOnResume()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc",
            Cik: "0000320193",
            Cusip: "037833100"
        );
        var holder = new InstitutionalHolder { Cik = "1067983", Name = "BIG FUND" };
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(issuer, holder);
            // Filing 000010 was previously stored under q1 (stale period); its true period is q2.
            seed.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = issuer.Id,
                    InstitutionalHolderId = holder.Id,
                    ReportDate = q1,
                    FilingDate = new DateOnly(2026, 5, 1),
                    FilingType = FilingType.Form13F,
                    AccessionNumber = "0001067983-26-000010",
                    Shares = 900,
                    Value = 90_000,
                    ShareType = ShareType.Shares,
                    Cusip = "037833100",
                }
            );
            seed.AddRange(
                new ProcessedFiling { AccessionNumber = "0001067983-26-000011" },
                new ProcessedFiling { AccessionNumber = "0001067983-26-000012" }
            );
            await seed.SaveChangesAsync();
            await new HoldingsImportFailureRepository(seed).EnqueueRecovery(
                "0001067983-26-000010",
                "1067983",
                new DateOnly(2026, 5, 1),
                CancellationToken.None,
                reason: HoldingsImportFailureReason.StoredReplay
            );
        }

        var interruptQ1Amendment = true;
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings("1067983", null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "0001067983-26-000010",
                        Form = "13F-HR",
                        FilingDate = new(2026, 5, 1),
                        ReportDate = q2,
                    },
                    new()
                    {
                        AccessionNumber = "0001067983-26-000011",
                        Form = "13F-HR/A",
                        FilingDate = new(2026, 6, 1),
                        ReportDate = q1,
                    },
                    new()
                    {
                        AccessionNumber = "0001067983-26-000012",
                        Form = "13F-HR",
                        FilingDate = new(2026, 11, 1),
                        ReportDate = q3,
                    },
                }
            );
        edgar
            .GetFilingArtifactNames("1067983", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var accession = call.ArgAt<string>(1);
                if (accession == "0001067983-26-000011" && interruptQ1Amendment)
                    throw new OperationCanceledException();
                return new List<string> { "primary_doc.xml", "infotable.xml" };
            });
        edgar
            .GetDocumentFileBytes(
                "1067983",
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var accession = call.ArgAt<string>(1);
                var file = call.ArgAt<string>(2);
                var isQ1Amend = accession == "0001067983-26-000011";
                var xml = file.Equals("primary_doc.xml", StringComparison.OrdinalIgnoreCase)
                    ? BuildCoverXml(
                        "0001067983",
                        isQ1Amend ? "03-31-2026" : "06-30-2026",
                        isQ1Amend
                    )
                    : BuildInfoTableXml(isQ1Amend ? 4000 : 1200);
                return Encoding.UTF8.GetBytes(xml);
            });

        var contexts = new List<EquiblesFinancialDbContext>();
        try
        {
            var (recoveryFactory, _) = BuildRealRecovery(edgar, contexts);
            await using (var db1 = fixture.CreateDbContext())
            {
                var act = () =>
                    recoveryFactory(db1).Recover(new DateOnly(2020, 1, 1), CancellationToken.None);
                await act.Should().ThrowAsync<OperationCanceledException>();
            }

            await using (var mid = fixture.CreateDbContext())
            {
                // The stale q1 row is already vacated; q1-amend must be persisted as StoredReplay.
                (
                    await mid.Set<InstitutionalHolding>()
                        .AsNoTracking()
                        .AnyAsync(h => h.ReportDate == q1)
                )
                    .Should()
                    .BeFalse();
                var midFailures = await mid.Set<HoldingsImportFailure>()
                    .AsNoTracking()
                    .ToDictionaryAsync(r => r.AccessionNumber);
                midFailures.Should().ContainKey("0001067983-26-000011");
                midFailures["0001067983-26-000011"]
                    .Reason.Should()
                    .Be(HoldingsImportFailureReason.StoredReplay);
                midFailures["0001067983-26-000011"].ResolvedAt.Should().BeNull();
                midFailures.Should().NotContainKey("0001067983-26-000012");

                await mid.Set<HoldingsImportFailure>()
                    .ExecuteUpdateAsync(s =>
                        s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddMinutes(-1))
                    );
            }

            interruptQ1Amendment = false;
            await using (var db2 = fixture.CreateDbContext())
                await recoveryFactory(db2)
                    .Recover(new DateOnly(2020, 1, 1), CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var q1Restored = await verify
                .Set<InstitutionalHolding>()
                .AsNoTracking()
                .SingleAsync(h => h.ReportDate == q1);
            q1Restored.AccessionNumber.Should().Be("0001067983-26-000011");
            q1Restored.Shares.Should().Be(4000);
            var finalRows = await verify.Set<HoldingsImportFailure>().AsNoTracking().ToListAsync();
            finalRows.Should().OnlyContain(r => r.ResolvedAt != null);
            await edgar
                .DidNotReceive()
                .GetFilingArtifactNames(
                    "1067983",
                    "0001067983-26-000012",
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            foreach (var ctx in contexts)
                ctx.Dispose();
        }
    }

    [Fact]
    public async Task GetStored13FReportDates_TreatsZeroRestatementRollupAsStored_AndHandlesNullDeclaredTotalValue()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var holder = new InstitutionalHolder { Cik = "123", Name = "Manager" };
        await using var db = fixture.CreateDbContext();
        db.Add(holder);
        db.AddRange(
            new InstitutionalFiling
            {
                InstitutionalHolderId = holder.Id,
                ReportDate = q1,
                FilingDate = new DateOnly(2026, 5, 1),
                AccessionNumber = "zero-restatement",
                FilingType = FilingType.Form13F,
                IsAmendment = true,
                PositionCount = 0,
                DeclaredPositionCount = 0,
                DeclaredTotalValue = 0,
            },
            new InstitutionalFiling
            {
                InstitutionalHolderId = holder.Id,
                ReportDate = q1,
                FilingDate = new DateOnly(2026, 5, 2),
                AccessionNumber = "rollup-null-declared",
                FilingType = FilingType.Form13F,
                IsAmendment = true,
                PositionCount = 0,
                DeclaredPositionCount = null,
                DeclaredTotalValue = null,
            }
        );
        await db.SaveChangesAsync();

        var rows = await new InstitutionalHoldingRepository(db).GetStored13FReportDates(
            ["zero-restatement", "rollup-null-declared"],
            CancellationToken.None
        );

        var byAccession = rows.ToDictionary(r => r.AccessionNumber);
        byAccession["zero-restatement"].ReportDate.Should().Be(q1);
        byAccession["zero-restatement"]
            .HasStoredHoldings.Should()
            .BeTrue("a verified zero-position restatement rollup is already stored");
        byAccession["rollup-null-declared"].ReportDate.Should().Be(q1);
        byAccession["rollup-null-declared"].HasStoredHoldings.Should().BeFalse();
    }

    private (
        Func<EquiblesFinancialDbContext, HoldingsImportRecoveryService> RecoveryFactory,
        Realtime13FIngestionService Ingestion
    ) BuildRealRecovery(ISecEdgarClient edgar, List<EquiblesFinancialDbContext> contexts)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx = fixture.CreateDbContext();
                contexts.Add(ctx);
                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
                sp.GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(ctx));
                sp.GetService(typeof(InstitutionalHolderRepository))
                    .Returns(new InstitutionalHolderRepository(ctx));
                sp.GetService(typeof(InstitutionalHoldingRepository))
                    .Returns(new InstitutionalHoldingRepository(ctx));
                sp.GetService(typeof(ProcessedFilingRepository))
                    .Returns(new ProcessedFilingRepository(ctx));
                sp.GetService(typeof(HoldingsImportFailureRepository))
                    .Returns(new HoldingsImportFailureRepository(ctx));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });
        var prices = Substitute.For<IStockPriceProvider>();
        prices
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var dict = new Dictionary<(Guid, string, DateOnly), decimal>();
                foreach (
                    var (id, ticker, date) in call.ArgAt<IEnumerable<(Guid, string, DateOnly)>>(0)
                )
                    dict[(id, ticker, date)] = 100m;
                return Task.FromResult(dict);
            });
        var importService = new HoldingsImportService(
            scopeFactory,
            Substitute.For<ILogger<HoldingsImportService>>(),
            Options.Create(new WorkerOptions()),
            prices,
            Substitute.For<MassTransit.IBus>()
        );
        var ingestion = new Realtime13FIngestionService(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            importService,
            scopeFactory,
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        return (
            db => new HoldingsImportRecoveryService(
                new HoldingsImportFailureRepository(db),
                new InstitutionalHoldingRepository(db),
                new RealtimeSweepStateRepository(db),
                edgar,
                ingestion,
                Substitute.For<ILogger<HoldingsImportRecoveryService>>()
            ),
            ingestion
        );
    }

    private static string BuildCoverXml(
        string paddedCik,
        string reportDateMmDdYyyy,
        bool isAmendment
    ) =>
        $"""
            <edgarSubmission xmlns="http://www.sec.gov/edgar/thirteenffiler">
              <headerData><filerInfo><filer><credentials><cik>{paddedCik}</cik></credentials></filer></filerInfo></headerData>
              <formData><coverPage>
                <reportCalendarOrQuarter>{reportDateMmDdYyyy}</reportCalendarOrQuarter>
                <isAmendment>{(isAmendment ? "true" : "false")}</isAmendment>
                {(
                isAmendment
                    ? "<amendmentInfo><amendmentType>RESTATEMENT</amendmentType></amendmentInfo>"
                    : ""
            )}
                <filingManager><name>BIG FUND</name></filingManager>
                <form13FFileNumber>028-1</form13FFileNumber>
              </coverPage></formData>
            </edgarSubmission>
            """;

    private static string BuildInfoTableXml(long shares) =>
        $"""
            <informationTable xmlns="http://www.sec.gov/edgar/document/thirteenf/informationtable">
              <infoTable>
                <nameOfIssuer>APPLE INC</nameOfIssuer><titleOfClass>COM</titleOfClass>
                <cusip>037833100</cusip><value>{shares * 100}</value>
                <shrsOrPrnAmt><sshPrnamt>{shares}</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
                <investmentDiscretion>SOLE</investmentDiscretion>
                <votingAuthority><Sole>{shares}</Sole><Shared>0</Shared><None>0</None></votingAuthority>
              </infoTable>
            </informationTable>
            """;
}
