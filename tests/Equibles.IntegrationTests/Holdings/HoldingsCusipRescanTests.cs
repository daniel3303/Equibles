using System.IO.Compression;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Consumers;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.IntegrationTests.Worker;
using Equibles.Messaging.Contracts.CommonStocks;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class HoldingsCusipRescanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string First = "2023q1_form13f.zip";
    private const string Second = "2023q2_form13f.zip";
    private static readonly DateOnly Floor = new(2020, 1, 1);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private static HoldingsCusipRescanService Service(
        EquiblesFinancialDbContext db,
        ISecEdgarClient edgar,
        HoldingsCusipRescanRepository requests = null
    ) =>
        new(
            requests ?? new HoldingsCusipRescanRepository(db),
            new HoldingsReplayBatchRepository(db),
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsDataSetClient(edgar, Substitute.For<ILogger<HoldingsDataSetClient>>()),
            new HoldingsImportFailureRepository(db),
            new InstitutionalHoldingRepository(db),
            new EquityIssuerRepository(db),
            new HoldingsRescanSignal(),
            new HoldingsRealtimeReplaySignal(),
            Substitute.For<ILogger<HoldingsCusipRescanService>>()
        );

    private async Task Seed()
    {
        await using var db = fixture.CreateDbContext();
        db.AddRange(
            new ProcessedDataSet
            {
                FileName = First,
                ParserVersion = ProcessedDataSet.CurrentParserVersion,
            },
            new ProcessedDataSet
            {
                FileName = Second,
                ParserVersion = ProcessedDataSet.CurrentParserVersion,
            },
            new HoldingsCusipRescan
            {
                ScanRuleVersion = HoldingsCusipRescanService.ScanRuleVersion,
                EquityIssuerId = Guid.NewGuid(),
                Ticker = "TEST",
                PreviousCusip = "OLD",
                Cusip = "NEW",
            }
        );
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task InterruptedScan_RestartsAtNextArchive_PreservesLedger_AndFindsMissingHoldingsFromSource()
    {
        await Seed();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(First)))
            .Returns(_ => Source("OLD"));
        edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(Second)))
            .Returns<Task<Stream>>(_ => throw new IOException("unavailable"));
        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar)
                .Invoking(service => service.Scan(Floor, CancellationToken.None))
                .Should()
                .ThrowAsync<IOException>();
        await using (var db = fixture.CreateDbContext())
        {
            (await db.Set<HoldingsCusipRescan>().SingleAsync())
                .ScannedThrough.Should()
                .Be(new DateOnly(2023, 3, 31));
            (await db.Set<HoldingsCusipRescan>().SingleAsync()).CompletedAt.Should().BeNull();
            (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
            // Every affected filing is queued, not only the filer's earliest.
            (await db.Set<HoldingsImportFailure>().OrderBy(row => row.FilingDate).ToListAsync())
                .Select(row => (row.AccessionNumber, row.Cik))
                .Should()
                .Equal(("original", "123"), ("later", "123"));
            (await db.Set<ProcessedDataSet>().CountAsync()).Should().Be(2);
            var coverage = new HoldingsImportCoverage(
                new HoldingsImportFailureRepository(db),
                new ProcessedDataSetRepository(db),
                new RealtimeSweepStateRepository(db),
                new HoldingsCusipRescanRepository(db)
            );
            (await coverage.GetIncompleteReason(default)).Should().Contain("being reconciled");
            // An identity arriving after the first archive must start its own scan at the beginning.
            db.Add(
                new HoldingsCusipRescan
                {
                    ScanRuleVersion = HoldingsCusipRescanService.ScanRuleVersion,
                    EquityIssuerId = Guid.NewGuid(),
                    Cusip = "OTHER",
                }
            );
            await db.SaveChangesAsync();
        }
        edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(Second)))
            .Returns(_ => Source("NONE"));
        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);
        await edgar.Received(2).DownloadStream(Arg.Is<string>(url => url.EndsWith(First)));
        await edgar.Received(2).DownloadStream(Arg.Is<string>(url => url.EndsWith(Second)));
        await using (var db = fixture.CreateDbContext())
        {
            (await db.Set<HoldingsCusipRescan>().CountAsync(row => row.CompletedAt != null))
                .Should()
                .Be(2);
            (await db.Set<ProcessedDataSet>().Select(row => row.FileName).ToListAsync())
                .Should()
                .BeEquivalentTo(
                    First,
                    Second,
                    ProcessedDataSet.RescanRealtimeReplayPendingFileName,
                    ProcessedDataSet.RescanCatchUpFileName
                );
            (await db.Set<HoldingsImportFailure>().Select(row => row.AccessionNumber).ToListAsync())
                .Should()
                .BeEquivalentTo("original", "later", "unrelated");
        }
    }

    [Fact]
    public async Task Scan_QueuesAStoredFilingAsAReplay_AndOneWithNothingStoredAsPending()
    {
        await Seed();
        await using (var db = fixture.CreateDbContext())
        {
            var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "HELD",
                Name: "Held stock"
            );
            var holder = new InstitutionalHolder { Cik = "123", Name = "Filer" };
            db.AddRange(stock, holder);
            // The amendment stored another position; the original's only one waited on the CUSIP.
            db.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder.Id,
                    ReportDate = new DateOnly(2022, 12, 31),
                    FilingDate = new DateOnly(2023, 2, 15),
                    FilingType = FilingType.Form13F,
                    Shares = 100,
                    Value = 1000,
                    AccessionNumber = "later",
                    ShareType = ShareType.Shares,
                }
            );
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("NEW"));

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().ToListAsync())
            .Select(row => (row.AccessionNumber, row.Reason))
            .Should()
            .BeEquivalentTo([
                ("original", HoldingsImportFailureReason.PendingRecovery),
                ("later", HoldingsImportFailureReason.StoredReplay),
            ]);
    }

    [Fact]
    public async Task Scan_StoppedBeforeItsStepWasRecorded_QueuesFilingsAndReplayOnce()
    {
        await Seed();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("NEW"));
        async Task<(List<HoldingsImportFailure>, List<ProcessedDataSet>)> Work()
        {
            await using var read = fixture.CreateDbContext();
            return (
                await read.Set<HoldingsImportFailure>().AsNoTracking().ToListAsync(),
                await read.Set<ProcessedDataSet>().AsNoTracking().ToListAsync()
            );
        }
        (List<HoldingsImportFailure> Filings, List<ProcessedDataSet> Markers) left = default;

        await StoppedStep.RunTwice(
            fixture,
            async token =>
            {
                await using var db = fixture.CreateDbContext();
                await Service(db, edgar).Scan(Floor, token);
            },
            async () => left = await Work()
        );

        left.Filings.Should().NotBeEmpty();
        left.Markers.Should()
            .Contain(row => row.FileName == ProcessedDataSet.RescanRealtimeReplayPendingFileName);
        var (filings, markers) = await Work();
        filings.Should().BeEquivalentTo(left.Filings);
        markers.Should().BeEquivalentTo(left.Markers);
        await edgar.Received(2).DownloadStream(Arg.Any<string>());
    }

    [Fact]
    public async Task FailedCheckpoint_RollsBackQueuedRecoveries_AndLeavesArchiveEligible()
    {
        await Seed();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("NEW"));
        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar, new FailSave(db))
                .Invoking(service => service.Scan(Floor, CancellationToken.None))
                .Should()
                .ThrowAsync<IOException>();
        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().CountAsync()).Should().Be(0);
        (await verify.Set<HoldingsCusipRescan>().SingleAsync()).ScannedThrough.Should().BeNull();
    }

    [Fact]
    public async Task NewIdentityRecovery_CannotBeAcknowledgedByOlderInFlightRecovery()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.EnqueueRecovery(
            "original",
            "123",
            new DateOnly(2023, 2, 1),
            CancellationToken.None
        );
        var startedBeforeIdentityChange = DateTime.UtcNow.AddMinutes(-1);
        await db.Set<HoldingsImportFailure>()
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(
                    row => row.LastAttemptAt,
                    startedBeforeIdentityChange.AddMinutes(-1)
                )
            );
        await failures.EnqueueRecovery(
            "original",
            "123",
            new DateOnly(2023, 2, 1),
            CancellationToken.None,
            supersedesActiveAttempt: true
        );
        await failures.Resolve("original", CancellationToken.None, startedBeforeIdentityChange);
        (await db.Set<HoldingsImportFailure>().SingleAsync()).ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task RedeliveredMessage_DoesNotResetCompletedOrInProgressRequests()
    {
        await using var db = fixture.CreateDbContext();
        var context = Substitute.For<ConsumeContext<StockCusipChanged>>();
        var id = Guid.NewGuid();
        context.MessageId.Returns(id);
        context.Message.Returns(new StockCusipChanged(Guid.NewGuid(), "TEST", "OLD", "NEW"));
        var consumer = new StockCusipChangedConsumer(
            new HoldingsCusipRescanRepository(db),
            new HoldingsReplayBatchRepository(db),
            new EquityIssuerRepository(db),
            new HoldingsRescanSignal(),
            Substitute.For<ILogger<StockCusipChangedConsumer>>()
        );
        await consumer.Consume(context);
        await db.Set<HoldingsCusipRescan>()
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(row => row.ScannedThrough, new DateOnly(2023, 3, 31))
            );
        await consumer.Consume(context);
        (await db.Set<HoldingsCusipRescan>().CountAsync()).Should().Be(1);
        (await db.Set<HoldingsCusipRescan>().SingleAsync())
            .ScannedThrough.Should()
            .Be(new DateOnly(2023, 3, 31));
    }

    [Theory]
    [InlineData("bad-header", "CUSIP\nNEW\n")]
    [InlineData("missing-accession", "ACCESSION_NUMBER\tCUSIP\nabsent\tNEW\n")]
    [InlineData("short-row", "ACCESSION_NUMBER\tCUSIP\noriginal\n")]
    [InlineData("blank-accession", "ACCESSION_NUMBER\tCUSIP\n\tNEW\n")]
    [InlineData("duplicate-column", "ACCESSION_NUMBER\tCUSIP\tcusip\noriginal\tOTHER\tNEW\n")]
    public async Task MalformedSource_NeverAdvancesArchiveCursor(string _, string info)
    {
        await Seed();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("NEW", info));
        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar)
                .Invoking(service => service.Scan(Floor, CancellationToken.None))
                .Should()
                .ThrowAsync<InvalidDataException>();
        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsCusipRescan>().SingleAsync()).ScannedThrough.Should().BeNull();
        (await verify.Set<HoldingsImportFailure>().CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("ACCESSION_NUMBER\tCUSIP\noriginal\tNEW\textra\n")]
    [InlineData("UNUSED\taccession_number\tcusip\tOPTIONAL\n\toriginal\tNEW\n")]
    public async Task UnusedColumns_DoNotBlockValidSourceRecovery(string info)
    {
        await Seed();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("NEW", info));
        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);
        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsCusipRescan>().SingleAsync()).CompletedAt.Should().NotBeNull();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("original");
    }

    // 2021q3_form13f.zip: a 13F-NT/A (0000765207-21-000059) carries info-table rows under a
    // rescanned CUSIP. The importer stores no position of a notice, so no recovery is owed.
    [Fact]
    public async Task NoticeCarryingAMatchedCusip_DoesNotHoldTheArchiveCursor()
    {
        await Seed();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "NEW",
                    "ACCESSION_NUMBER\tCUSIP\noriginal\tNEW\nnotice\tNEW\n",
                    "notice\t0000765207\t13-AUG-2021\t30-JUN-2021\t13F-NT/A\n"
                )
            );
        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);
        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsCusipRescan>().SingleAsync()).CompletedAt.Should().NotBeNull();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("original");
    }

    // Prod, 2026-12: 44 requests named 87,769 filings and 84,498 of them already stored the
    // position. Each queued filing re-applies its filer's later filings, so they are left alone.
    // A replay finds the stored row by the filer's own spelling, so a row spelled otherwise
    // proves nothing: the replay could land on another filing's row.
    [Theory]
    [InlineData("30303m102", "30303m102", 1)]
    [InlineData("30303m102", "30303M102", 2)]
    public async Task FilingStoringTheCusipAsFiled_IsNotQueued_AndOneWithoutItIs(
        string filed,
        string stored,
        int queued
    )
    {
        await SeedIssuerRequest(Stored("later", stored));
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source(filed));

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsCusipRescan>().SingleAsync()).CompletedAt.Should().NotBeNull();
        var failures = await verify.Set<HoldingsImportFailure>().ToListAsync();
        failures.Should().HaveCount(queued).And.Contain(row => row.AccessionNumber == "original");
    }

    // A filer's zero share count is recovered at import from the listing's price, and the CUSIP
    // may resolve to a priced listing only now.
    [Fact]
    public async Task FilingStoringTheCusipWithNoQuantity_IsQueued()
    {
        await SeedIssuerRequest(Stored("later", "30303M102", shares: 0));
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("30303M102"));

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().CountAsync()).Should().Be(2);
    }

    // A filer splits one position across rows (one per other manager) and the importer stores
    // their sum. A zero row may be recovered from the listing's price, and a total that differs
    // from the filed one was repaired at import or is missing a row.
    [Theory]
    [InlineData(60, 40, "5000", 1)]
    [InlineData(60, 40, "invalid", 1)]
    [InlineData(60, 40, "", 1)]
    [InlineData(100, 50, "5000", 2)]
    [InlineData(100, 0, "5000", 2)]
    public async Task FilingWhoseRowsDoNotSumToTheStoredQuantity_IsQueued(
        long first,
        long second,
        string secondValue,
        int queued
    )
    {
        await SeedIssuerRequest(Stored("later", "30303M102"));
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "original\t30303M102\tSH\t\t100\t5000\n"
                        + $"later\t30303M102\tSH\t\t{first}\t5000\n"
                        + $"later\t30303M102\tSH\t\t{second}\t{secondValue}\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().CountAsync()).Should().Be(queued);
    }

    // Some filers write the position's value into the share count, and the importer rewrites it
    // from the listing's price, which a new listing can change.
    [Fact]
    public async Task FilingWhoseShareCountRepeatsItsValue_IsQueued()
    {
        await SeedIssuerRequest(Stored("later", "30303M102"));
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "later\t30303M102\tSH\t\t100\t100\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    // The same accession stored under two holders gives two rows of one position; they must not
    // count as the filing's shares and its put.
    [Fact]
    public async Task TwoStoredRowsOfOnePosition_DoNotStandInForAMissingOne()
    {
        var stock = await SeedIssuerRequest(Stored("later", "30303M102"));
        await using (var db = fixture.CreateDbContext())
        {
            var second = new InstitutionalHolder { Cik = "456", Name = "Second filer" };
            db.Add(second);
            db.Add(Holding(stock, second.Id, "later", "30303M102"));
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "later\t30303M102\tSH\t\t100\t5000\nlater\t30303M102\tSH\tPut\t100\t5000\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    // An import drops an original its filer restated within the archive and the restatement speaks
    // for the quarter, so it is left out. An amendment that only adds holdings replaces nothing,
    // and an original whose accession still stores a row, here another CUSIP in another quarter,
    // is replayed to clear it.
    [Theory]
    [InlineData("RESTATEMENT", false, 0)]
    [InlineData("NEW HOLDINGS", false, 1)]
    [InlineData("RESTATEMENT", true, 1)]
    public async Task OriginalRestatedWithinTheArchive_IsQueuedOnlyWhileItsAccessionStoresARow(
        string amendment,
        bool originalStoresAStaleRow,
        int queued
    )
    {
        await SeedIssuerRequest(
            Stored("later", "30303M102"),
            alsoStored: originalStoresAStaleRow
                ? Stored("original", "999999999", reportDate: new DateOnly(2022, 9, 30))
                : null
        );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    coverPages: "ACCESSION_NUMBER\tISAMENDMENT\tAMENDMENTTYPE\n"
                        + $"original\tN\t\nlater\tY\t{amendment}\nunrelated\tN\t\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().Select(row => row.AccessionNumber).ToListAsync())
            .Should()
            .BeEquivalentTo(Enumerable.Repeat("original", queued));
    }

    // A primary CUSIP and its alias are one listing: the importer stores their legs as one summed
    // row, so two rows each matching one leg (the accession under two holders) are not that row.
    [Fact]
    public async Task TwoCusipsOfOneListingStoredApart_AreQueued()
    {
        var stock = await SeedIssuerRequest(Stored("later", "30303M102"));
        await using (var db = fixture.CreateDbContext())
        {
            var second = new InstitutionalHolder { Cik = "456", Name = "Second filer" };
            db.Add(second);
            db.Add(new EquityIssuerCusipAlias { EquityIssuerId = stock, Cusip = "30303M995" });
            db.Add(Holding(stock, second.Id, "later", "30303M995", shares: 50));
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "later\t30303M102\tSH\t\t100\t5000\nlater\t30303M995\tSH\t\t50\t2500\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    // A request that names the CUSIPs whose security changed is scanned for those alone; one that
    // does not say is scanned for every CUSIP its issuer claims.
    [Theory]
    [InlineData(null, new[] { "later", "unrelated", "other" })]
    [InlineData("30303m201", new[] { "later", "unrelated" })]
    public async Task RequestNamingItsChangedCusips_LeavesTheIssuersOtherCusipsUnscanned(
        string changedCusip,
        string[] queued
    )
    {
        var stock = await SeedIssuerRequest(
            Stored("later", "30303M102"),
            changedCusips: changedCusip == null ? null : [changedCusip]
        );
        await using (var db = fixture.CreateDbContext())
        {
            db.Add(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = stock,
                    ListedTicker = "SIBL",
                    Cusip = "30303M201",
                }
            );
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "later\t30303M102\tSH\t\t100\t5000\nlater\t30303M201\tSH\t\t100\t5000\n"
                        + "unrelated\t30303M201\tSH\t\t100\t5000\nother\t30303M102\tSH\t\t100\t5000\n",
                    "other\t0000789\t01-FEB-2023\t31-DEC-2022\t13F-HR\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().Select(row => row.AccessionNumber).ToListAsync())
            .Should()
            .BeEquivalentTo(queued);
    }

    // The importer stores a listing's CUSIPs as one summed row, so a changed CUSIP is judged with
    // every other CUSIP of its listing: alone, its stored leg would read as a settled position.
    [Fact]
    public async Task ChangedCusipSharingAListing_IsScannedWithTheListingsOtherCusips()
    {
        var stock = await SeedIssuerRequest(
            Stored("later", "30303M102"),
            changedCusips: ["30303M995"]
        );
        await using (var db = fixture.CreateDbContext())
        {
            var second = new InstitutionalHolder { Cik = "456", Name = "Second filer" };
            db.Add(second);
            db.Add(new EquityIssuerCusipAlias { EquityIssuerId = stock, Cusip = "30303M995" });
            db.Add(Holding(stock, second.Id, "later", "30303M995", shares: 50));
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "later\t30303M102\tSH\t\t100\t5000\nlater\t30303M995\tSH\t\t50\t2500\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    // A cursor or a completion written by a scan that read fewer CUSIPs says nothing about the
    // ones this scan adds: an older release still running can write either after the upgrade.
    [Theory]
    [InlineData(0, false, 2)]
    [InlineData(0, true, 2)]
    [InlineData(HoldingsCusipRescanService.ScanRuleVersion, false, 0)]
    [InlineData(HoldingsCusipRescanService.ScanRuleVersion, true, 0)]
    public async Task RequestOfAnOlderScanRule_IsScannedAgainFromTheFirstArchive(
        int version,
        bool completed,
        int queued
    )
    {
        var closed = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await SeedIssuerRequest();
        await using (var db = fixture.CreateDbContext())
            await db.Set<HoldingsCusipRescan>()
                .ExecuteUpdateAsync(setters =>
                    setters
                        .SetProperty(row => row.ScannedThrough, new DateOnly(2023, 3, 31))
                        .SetProperty(row => row.CompletedAt, completed ? closed : null)
                        .SetProperty(row => row.ScanRuleVersion, version)
                );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("30303M102"));

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().CountAsync()).Should().Be(queued);
        var request = await verify.Set<HoldingsCusipRescan>().SingleAsync();
        request.ScanRuleVersion.Should().Be(HoldingsCusipRescanService.ScanRuleVersion);
        // A request closed under the current rule is left alone, its completion time included.
        if (completed && version == HoldingsCusipRescanService.ScanRuleVersion)
            request.CompletedAt.Should().Be(closed);
        else
            request.CompletedAt.Should().BeAfter(closed);
    }

    // The request's previous CUSIP now belongs to another issuer, whose second CUSIP at the same
    // listing merges into the same stored row on a replay: the scan has to see that leg too.
    [Fact]
    public async Task AnotherCusipOfTheOwnerOfARequestedCusip_IsScannedWithIt()
    {
        await SeedIssuerRequest(previousCusip: "68389X105");
        await using (var db = fixture.CreateDbContext())
        {
            var owner = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "OWNR",
                Name: "Owner",
                Cusip: "68389X105"
            );
            var holder = new InstitutionalHolder { Cik = "123", Name = "Filer" };
            db.AddRange(owner, holder);
            db.Add(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = owner.Id,
                    ListedTicker = "OWNR",
                    Cusip = "68389X204",
                }
            );
            db.Add(Holding(owner.Id, holder.Id, "later", "68389X105"));
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "later\t68389X105\tSH\t\t100\t5000\nlater\t68389X204\tSH\t\t50\t2500\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    // A replay deletes the accession's rows under another quarter, whatever spelling they carry.
    [Fact]
    public async Task FilingAlsoStoringTheCusipUnderAnotherSpellingAndQuarter_IsQueued()
    {
        await SeedIssuerRequest(
            Stored("later", "30303m102"),
            alsoStored: Stored("later", "30303M102", reportDate: new DateOnly(2022, 9, 30))
        );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("30303m102"));

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().CountAsync()).Should().Be(2);
    }

    // Without the option column the archive does not say whether the stored shares are the
    // filing's whole position in the CUSIP.
    [Fact]
    public async Task FilingWhoseKindColumnsTheArchiveLacks_IsQueued()
    {
        await SeedIssuerRequest(Stored("later", "30303M102"));
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\nlater\t30303M102\tSH\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    // Prod, 2026-11-30: 43 requests followed a sibling listing's CUSIP and named only the
    // issuer's presentation CUSIP, so a filing holding just the sibling was never looked for.
    [Fact]
    public async Task CusipTheIssuerClaimsButTheRequestDoesNotName_IsScanned()
    {
        var stock = await SeedIssuerRequest(Stored("later", "30303M102"));
        await using (var db = fixture.CreateDbContext())
        {
            db.Add(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = stock,
                    ListedTicker = "SIBL",
                    Cusip = "30303M201",
                }
            );
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "later\t30303M102\tSH\t\t100\t5000\nlater\t30303M201\tSH\t\t100\t5000\nunrelated\t30303M201\tSH\t\t100\t5000\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        // "later" stores the presentation CUSIP and still owes the sibling position.
        (
            await verify
                .Set<HoldingsImportFailure>()
                .Select(row => row.AccessionNumber)
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo("later", "unrelated");
    }

    [Fact]
    public async Task FilingStoringTheCusipUnderAnotherIssuer_IsQueued()
    {
        await SeedIssuerRequest();
        await using (var db = fixture.CreateDbContext())
        {
            var other = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "ELSE", Name: "Else");
            var holder = new InstitutionalHolder { Cik = "123", Name = "Filer" };
            db.AddRange(other, holder);
            db.Add(Holding(other.Id, holder.Id, "later", "30303M102"));
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source("30303M102"));

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().Select(row => row.AccessionNumber).ToListAsync())
            .Should()
            .BeEquivalentTo("original", "later");
    }

    // A CUSIP no issuer claims any more resolves to nothing on a replay, so its stored rows are
    // exactly what the replay must revisit.
    [Fact]
    public async Task FilingStoringACusipNobodyClaimsNow_IsQueued()
    {
        await SeedIssuerRequest(Stored("later", "RETIRED01"), previousCusip: "RETIRED01");
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\nlater\tRETIRED01\tSH\t\t100\t5000\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    // A stored put under the CUSIP says nothing about its shares: the importer may have merged
    // them into another CUSIP's row before the two resolved apart.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task EachPositionOfTheCusip_NeedsItsOwnStoredRow(bool sharesStored, int queued)
    {
        await SeedIssuerRequest(
            Stored("later", "30303M102", OptionType.Put),
            alsoStored: sharesStored ? Stored("later", "30303M102") : null
        );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + "later\t30303M102\tSH\t\t100\t5000\nlater\t30303M102\tSH\tPut\t100\t5000\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().CountAsync()).Should().Be(queued);
    }

    // A replay moves a row the earlier parser stored under another quarter into the filing's own.
    [Fact]
    public async Task FilingStoringTheCusipUnderAnotherQuarter_IsQueued()
    {
        await SeedIssuerRequest(
            Stored("later", "30303M102", reportDate: new DateOnly(2022, 9, 30))
        );
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\nlater\t30303M102\tSH\t\t100\t5000\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    // The CUSIP moved to a sibling listing of the same issuer; the stored row still reads as the
    // presentation listing, and a replay may store the position at the sibling.
    [Fact]
    public async Task FilingStoringTheCusipAtAnotherListingOfItsIssuer_IsQueued()
    {
        var stock = await SeedIssuerRequest(Stored("later", "30303M201"));
        await using (var db = fixture.CreateDbContext())
        {
            db.Add(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = stock,
                    ListedTicker = "SIBL",
                    Cusip = "30303M201",
                }
            );
            await db.SaveChangesAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                Source(
                    "30303M102",
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\nlater\t30303M201\tSH\t\t100\t5000\n"
                )
            );

        await using (var db = fixture.CreateDbContext())
            await Service(db, edgar).Scan(Floor, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync())
            .AccessionNumber.Should()
            .Be("later");
    }

    private sealed record StoredPosition(
        string Accession,
        string Cusip,
        OptionType? Option,
        DateOnly? ReportDate,
        long Shares
    );

    private static StoredPosition Stored(
        string accession,
        string cusip,
        OptionType? option = null,
        DateOnly? reportDate = null,
        long shares = 100
    ) => new(accession, cusip, option, reportDate, shares);

    private static InstitutionalHolding Holding(
        Guid issuerId,
        Guid holderId,
        string accession,
        string cusip,
        OptionType? option = null,
        DateOnly? reportDate = null,
        long shares = 100
    ) =>
        new()
        {
            EquityIssuerId = issuerId,
            InstitutionalHolderId = holderId,
            ReportDate = reportDate ?? new DateOnly(2022, 12, 31),
            FilingDate = new DateOnly(2023, 2, 15),
            FilingType = FilingType.Form13F,
            Shares = shares,
            Value = 1000,
            AccessionNumber = accession,
            ShareType = ShareType.Shares,
            OptionType = option,
            Cusip = cusip,
        };

    // One archive, and a request for an issuer whose presentation security holds 30303M102.
    private async Task<Guid> SeedIssuerRequest(
        StoredPosition stored = null,
        string previousCusip = null,
        StoredPosition alsoStored = null,
        List<string> changedCusips = null
    )
    {
        await using var db = fixture.CreateDbContext();
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "HELD",
            Name: "Held stock",
            Cusip: "30303M102"
        );
        db.AddRange(
            stock,
            new ProcessedDataSet
            {
                FileName = First,
                ParserVersion = ProcessedDataSet.CurrentParserVersion,
            },
            new HoldingsCusipRescan
            {
                ScanRuleVersion = HoldingsCusipRescanService.ScanRuleVersion,
                EquityIssuerId = stock.Id,
                Ticker = "HELD",
                PreviousCusip = previousCusip,
                Cusip = "30303M102",
                ChangedCusips = changedCusips,
            }
        );
        if (stored != null)
        {
            var holder = new InstitutionalHolder { Cik = "123", Name = "Filer" };
            db.Add(holder);
            foreach (var row in new[] { stored, alsoStored }.Where(row => row != null))
                db.Add(
                    Holding(
                        stock.Id,
                        holder.Id,
                        row.Accession,
                        row.Cusip,
                        row.Option,
                        row.ReportDate,
                        row.Shares
                    )
                );
        }
        await db.SaveChangesAsync();
        return stock.Id;
    }

    private sealed class FailSave(EquiblesFinancialDbContext db) : HoldingsCusipRescanRepository(db)
    {
        public override Task SaveChanges() => throw new IOException("checkpoint write failed");
    }

    private static Stream Source(
        string cusip,
        string info = null,
        string moreSubmissions = null,
        string coverPages = null
    )
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("INFOTABLE.tsv").Open()))
                writer.Write(
                    info
                        ?? "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                            + $"original\t{cusip}\tSH\t\t100\t5000\nlater\t{cusip}\tSH\t\t100\t5000\nunrelated\tOTHER\tSH\t\t100\t5000\n"
                );
            using (var writer = new StreamWriter(archive.CreateEntry("SUBMISSION.tsv").Open()))
                writer.Write(
                    "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                        + "original\t0000123\t01-FEB-2023\t31-DEC-2022\t13F-HR\n"
                        + "later\t0000123\t15-FEB-2023\t31-DEC-2022\t13F-HR/A\n"
                        + "unrelated\t0000456\t01-FEB-2023\t31-DEC-2022\t13F-HR\n"
                        + moreSubmissions
                );
            if (coverPages != null)
            {
                using var writer = new StreamWriter(archive.CreateEntry("COVERPAGE.tsv").Open());
                writer.Write(coverPages);
            }
        }
        stream.Position = 0;
        return stream;
    }
}
