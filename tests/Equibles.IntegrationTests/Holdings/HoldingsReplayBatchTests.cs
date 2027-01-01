using System.Data;
using System.IO.Compression;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Consumers;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Messaging.Contracts.CommonStocks;
using Equibles.TestSupport;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// A batch of CUSIP conversions from its first commit to its one replay: real conversions announce
/// their changes, the consumer stores the requests, and the scan, the marker's reader, the gate and
/// the notice each treat them as the batch's phase asks.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HoldingsReplayBatchTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Archive = "2023q1_form13f.zip";
    private const string Cause = "Converted old numbers";
    private const string Rescan = "a rescan of the archives";
    private static readonly DateOnly Quarter = new(2022, 12, 31);
    private static readonly TimeSpan Limit = TimeSpan.FromHours(6);
    private static readonly CusipConversionBatchCounts Counts = new(1, 1, 30_000);

    private readonly EquityIssuer _first = EquityIssuerSeed.Create(
        Ticker: "AAA",
        Name: "First converted",
        Cusip: "037833100"
    );
    private readonly EquityIssuer _second = EquityIssuerSeed.Create(
        Ticker: "BBB",
        Name: "Second converted",
        Cusip: "30303M102"
    );
    private readonly EquityIssuer _unrelated = EquityIssuerSeed.Create(
        Ticker: "CCC",
        Name: "Unrelated",
        Cusip: "02079K107"
    );
    private const string FirstOld = "037833902";
    private const string SecondOld = "30303M904";

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly List<StockCusipChanged> _published = [];
    private readonly HoldingsRescanSignal _signal = new();
    private ServiceProvider _services;

    // What the archive files, as a filing of its own.
    private string _filedCusip = "594918104";

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source(_filedCusip));
        await _bus.Publish(Arg.Do<StockCusipChanged>(_published.Add), Arg.Any<CancellationToken>());
        _services = new ServiceCollection()
            .AddLogging()
            .AddScoped(_ => fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityIdentityManager>()
            .AddScoped<HoldingsCusipRescanRepository>()
            .AddScoped<HoldingsReplayBatchRepository>()
            .AddScoped<ProcessedDataSetRepository>()
            .AddScoped<ProcessedFilingRepository>()
            .AddScoped<RealtimeSweepStateRepository>()
            .AddScoped<HoldingsImportFailureRepository>()
            .AddScoped<InstitutionalHoldingRepository>()
            .AddScoped<HoldingsDataSetClient>()
            .AddScoped<HoldingsCusipRescanService>()
            .AddScoped<HoldingsImportCoverage>()
            .AddScoped<InstitutionalHolderRepository>()
            .AddScoped<HoldingsImportService>()
            .AddScoped<HoldingsArchiveCoverageService>()
            .AddSingleton(Options.Create(new WorkerOptions()))
            .AddSingleton(Substitute.For<IStockPriceProvider>())
            .AddScoped<StockCusipChangedConsumer>()
            .AddScoped<ErrorRepository>()
            .AddScoped<ErrorManager>()
            .AddScoped<ICusipConversionGate, HoldingsCusipConversionGate>()
            .AddScoped<ICusipConversionBatches, HoldingsReplayBatchService>()
            .AddSingleton<ErrorReporter>()
            .AddSingleton(_signal)
            .AddSingleton<HoldingsRealtimeReplaySignal>()
            .AddSingleton(_edgar)
            .AddSingleton(_bus)
            .BuildServiceProvider();
        await Save(
            _first,
            _second,
            _unrelated,
            Claim(_first, FirstOld),
            Claim(_second, SecondOld),
            new ProcessedDataSet
            {
                FileName = Archive,
                ParserVersion = ProcessedDataSet.CurrentParserVersion,
            },
            Swept(HoldingsImportCoverage.SweepWorkerName),
            Swept(HoldingsImportCoverage.DiscoveryWorkerName)
        );
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    [Theory]
    [InlineData(null)]
    [InlineData(HoldingsReplayBatchPhase.Closed)]
    [InlineData(HoldingsReplayBatchPhase.Replaying)]
    [InlineData(HoldingsReplayBatchPhase.Replayed)]
    [InlineData(HoldingsReplayBatchPhase.Expired)]
    public async Task NoOpenBatch_ScanGateAndMarkerWorkAsWithoutOne(HoldingsReplayBatchPhase? phase)
    {
        if (phase != null)
            await Save(Batch(DateTime.UtcNow.AddHours(-1), phase.Value));
        (await WaitingFor()).Should().BeNull();
        await Consume(Changed(_first, FirstOld));
        (await WaitingFor()).Should().Be(Rescan);
        (await WaitingFor(Guid.NewGuid())).Should().Be(Rescan);

        await Scan();

        (await Requests()).Should().ContainSingle().Which.CompletedAt.Should().NotBeNull();
        await Save(new ProcessedDataSet { FileName = ProcessedDataSet.RescanPendingFileName });
        await ReadMarker();
        (await Markers())
            .Should()
            .NotContain([ProcessedDataSet.RescanPendingFileName, Archive])
            .And.Contain(ProcessedDataSet.BackfillGuardFileName);
    }

    [Fact]
    public async Task Open_FirstConversionRolledBack_LeavesNoBatch()
    {
        CusipConversionBatch opened = null;
        await FluentActions
            .Awaiting(() =>
                Convert(
                    _first,
                    FirstOld,
                    async batches =>
                    {
                        opened = await batches.Open(Cause, Limit, Counts, default);
                        throw new OperationCanceledException("the process stops before the commit");
                    }
                )
            )
            .Should()
            .ThrowAsync<OperationCanceledException>();

        opened.Should().NotBeNull();
        (await GetOpen()).Should().BeNull();
        (await Batches()).Should().BeEmpty();
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Open_FirstConversionCommitted_IsFoundOpenAfterARestart()
    {
        await OpenWithFirstConversion();

        var found = await GetOpen();

        found.Cause.Should().Be(Cause);
        found.Counts.Should().Be(Counts);
        found.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow + Limit, TimeSpan.FromMinutes(1));
        // The event was lost with the process; the opener announces the conversion again.
        await Consume(_published.Single());
        await Scan();
        (await Requests()).Should().ContainSingle().Which.ScannedThrough.Should().BeNull();
    }

    [Fact]
    public async Task Open_OutsideATransaction_IsRefusedAsAMistake()
    {
        await FluentActions
            .Awaiting(() =>
                In<ICusipConversionBatches, CusipConversionBatch>(batches =>
                    batches.Open(Cause, Limit, Counts, default)
                )
            )
            .Should()
            .ThrowAsync<InvalidOperationException>();
        (await Batches()).Should().BeEmpty();
    }

    [Fact]
    public async Task InterruptedConversion_HoldsItsRequests_AndLetsOnlyItsOwnNextPassOn()
    {
        var earlier = await SaveRequest(_unrelated, DateTime.UtcNow.AddMinutes(-5));
        var batch = await OpenWithFirstConversion();
        await Consume(_published.Single());
        (await WaitingFor(batch.Id)).Should().Be(Rescan, "a request older than the batch counts");
        await TakeSignal();

        await Scan();

        var requests = await Requests();
        requests.Single(row => row.Id == earlier).CompletedAt.Should().NotBeNull();
        var held = requests.Single(row => row.Id != earlier);
        held.ScannedThrough.Should().BeNull();
        held.CompletedAt.Should().BeNull();
        (await IsSignalled()).Should().BeFalse("a held request must not wake scan after scan");

        (await WaitingFor(batch.Id)).Should().Be("the realtime sweep to catch up after a rescan");
        await SettleSweep();
        (await WaitingFor(batch.Id)).Should().BeNull();
        (await WaitingFor()).Should().Be(Rescan);
        (await WaitingFor(Guid.NewGuid())).Should().Be(Rescan);

        // Whatever wrote a marker meanwhile, a walk now would miss the conversions still to come.
        await Save(new ProcessedDataSet { FileName = ProcessedDataSet.RescanPendingFileName });
        await ReadMarker();
        (await Markers()).Should().Contain([ProcessedDataSet.RescanPendingFileName, Archive]);
        (await GetOpen()).Id.Should().Be(batch.Id);
    }

    [Fact]
    public async Task Close_WritesTheMarker_AndKeepsItsRequestsForTheScanAfterTheWalk()
    {
        var batch = await OpenWithFirstConversion();
        await Convert(_second, SecondOld);
        foreach (var change in _published)
            await Consume(change);
        await TakeSignal();

        (await Close(batch.Id)).Should().BeTrue();

        (await Markers()).Should().Contain([ProcessedDataSet.RescanPendingFileName, Archive]);
        (await IsSignalled())
            .Should()
            .BeTrue("the walk starts without waiting for the daily round");
        var closed = (await Batches()).Single();
        closed.Phase.Should().Be(HoldingsReplayBatchPhase.Closed);
        closed.ClosedAt.Should().NotBeNull();
        closed.RequestsHeld.Should().Be(2);
        // A round already past the marker step must not queue the filings the walk brings in, those
        // of an event still on its way at the close included.
        await Consume(Changed(_unrelated, "02079K909"));
        await Scan();
        (await Requests()).Should().OnlyContain(row => row.CompletedAt == null).And.HaveCount(3);

        await ReadMarker();
        await SaveImported();
        await Scan();

        (await Requests()).Should().OnlyContain(row => row.CompletedAt != null).And.HaveCount(3);
    }

    [Fact]
    public async Task EventAfterTheClose_IsHeldWhileTheMarkerStands_AndScannedOnceItIsTaken()
    {
        var batch = await OpenWithFirstConversion();
        await Consume(_published.Single());
        await Close(batch.Id);
        var closed = (await Batches()).Single();

        // Late in either way: a number of its own, or one the batch already has a request for.
        await Consume(Changed(_second, SecondOld));
        await Consume(_published.Single());
        await Scan();

        var requests = await Requests();
        requests.Select(row => row.EquityIssuerId).Should().BeEquivalentTo([_first.Id, _second.Id]);
        requests.Should().OnlyContain(row => row.CompletedAt == null && row.ScannedThrough == null);
        (await Notice(_second)).Should().Contain("being reconciled");
        (await Batches()).Single().Should().BeEquivalentTo(closed);

        await ReadMarker();
        await SaveImported();
        await Consume(Changed(_unrelated, "02079K909"));
        await Scan();

        (await Requests()).Should().OnlyContain(row => row.CompletedAt != null).And.HaveCount(3);
    }

    // The filing names a converted number whose position is not stored: what the scan would have
    // queued under its request, the audit records as missing for every issuer.
    [Theory]
    [InlineData("requests are held")]
    [InlineData("no event has arrived yet")]
    [InlineData("the marker stands")]
    [InlineData("an expiry no round has recorded")]
    public async Task CoverageAudit_WhileABatchIsUnread_RecordsNothingAndAddsNoNotice(string state)
    {
        _filedCusip = FirstOld;
        var batch = await OpenWithFirstConversion();
        if (state != "no event has arrived yet")
            await Consume(_published.Single());
        if (state == "the marker stands")
            await Close(batch.Id);
        if (state == "an expiry no round has recorded")
            await PassTimeLimit();

        await Audit();

        (await Failures()).Should().BeEmpty();
        (await Markers())
            .Should()
            .NotContain([
                ProcessedDataSet.CoverageAuditPendingFileName,
                ProcessedDataSet.CoverageAuditedFileName,
            ]);
        if (state != "the marker stands")
            (await Notice(_unrelated)).Should().BeNull();

        // The next round after an expiry: the scan queues the filing under its request first.
        if (state == "the marker stands")
            return;
        await PassTimeLimit();
        await ReadMarker();
        if (state == "no event has arrived yet")
            await Consume(_published.Single());
        await Scan();
        await Audit();

        (await Markers()).Should().Contain(ProcessedDataSet.CoverageAuditedFileName);
        (await Failures())
            .Should()
            .ContainSingle()
            .Which.Reason.Should()
            .Be(HoldingsImportFailureReason.PendingRecovery);
        (await Notice(_first)).Should().Contain("being reconciled");
        (await Notice(_unrelated)).Should().BeNull();
    }

    // One scan reads a thousand requests, so an expired batch can leave some for the next round.
    [Fact]
    public async Task CoverageAudit_ExpiredBatchWithMoreRequestsThanOneScanReads_WaitsForTheLast()
    {
        _filedCusip = FirstOld;
        await OpenWithFirstConversion();
        var startedAt = (await GetOpen()).StartedAt;
        await Save(
            Enumerable
                .Range(0, 1000)
                .Select(_ => Request(_unrelated, startedAt, "02079K909"))
                .ToArray<object>()
        );
        await Consume(_published.Single());
        await PassTimeLimit();
        await TakeSignal();
        await ReadMarker();

        await Scan();
        await Audit();

        (await Batches()).Single().Phase.Should().Be(HoldingsReplayBatchPhase.Expired);
        (await Requests())
            .Should()
            .ContainSingle(row => row.CompletedAt == null)
            .Which.EquityIssuerId.Should()
            .Be(_first.Id);
        (await Failures()).Should().BeEmpty();
        (await Markers()).Should().NotContain(ProcessedDataSet.CoverageAuditedFileName);
        (await Notice(_second)).Should().BeNull();
        (await IsSignalled()).Should().BeTrue("the next round reads the rest and audits");

        await ReadMarker();
        await Scan();
        await Audit();

        (await Requests()).Should().OnlyContain(row => row.CompletedAt != null);
        (await Failures())
            .Should()
            .ContainSingle()
            .Which.Reason.Should()
            .Be(HoldingsImportFailureReason.PendingRecovery);
        (await Markers()).Should().Contain(ProcessedDataSet.CoverageAuditedFileName);
        (await Notice(_second)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoverageAudit_BatchOpenedWhileItDownloads_StopsAndTakesBackOnlyItsOwnMarker(
        bool earlierAuditInterrupted
    )
    {
        if (earlierAuditInterrupted)
            await Save(
                new ProcessedDataSet { FileName = ProcessedDataSet.CoverageAuditPendingFileName }
            );
        _edgar
            .DownloadStream(Arg.Any<string>())
            .Returns<Task<Stream>>(async _ =>
            {
                await OpenWithFirstConversion();
                return Source(FirstOld);
            });

        await Audit();

        (await Failures()).Should().BeEmpty();
        (await Markers())
            .Contains(ProcessedDataSet.CoverageAuditPendingFileName)
            .Should()
            .Be(earlierAuditInterrupted);
    }

    [Fact]
    public async Task InterruptedReplay_StartsNoSecondOne()
    {
        var batch = await OpenWithFirstConversion();
        await Consume(_published.Single());
        await Close(batch.Id);
        await ReadMarker();
        var started = (await Batches()).Single();
        started.Phase.Should().Be(HoldingsReplayBatchPhase.Replaying);
        started.ReplayStartedAt.Should().NotBeNull();
        (await Markers()).Should().Equal(ProcessedDataSet.BackfillGuardFileName);

        // The process stops with one archive imported and the walk unfinished.
        await SaveImported();
        (await Close(batch.Id)).Should().BeFalse();
        await ReadMarker();

        (await Markers())
            .Should()
            .BeEquivalentTo(
                ProcessedDataSet.BackfillGuardFileName,
                ProcessedDataSet.RealtimeReplayPendingFileName,
                Archive
            );
        (await Batches()).Single().Should().BeEquivalentTo(started);

        await Worker().ApplyPendingRealtimeReplay(default);

        var ended = (await Batches()).Single();
        ended.Phase.Should().Be(HoldingsReplayBatchPhase.Replayed);
        ended.ReplayEndedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(29, HoldingsReplayBatchPhase.Replayed, false)]
    [InlineData(29, HoldingsReplayBatchPhase.Expired, false)]
    [InlineData(31, HoldingsReplayBatchPhase.Replayed, true)]
    public async Task Open_AfterAnEarlierBatch_WaitsThirtyDaysFromItsStart(
        int daysAgo,
        HoldingsReplayBatchPhase phase,
        bool accepted
    )
    {
        await Save(Batch(DateTime.UtcNow.AddDays(-daysAgo), phase));
        CusipConversionBatch opened = null;

        await Convert(
            _first,
            FirstOld,
            async batches => opened = await batches.Open(Cause, Limit, Counts, default)
        );
        await Consume(_published.Single());
        await Scan();

        (opened != null).Should().Be(accepted);
        (await GetOpen() != null).Should().Be(accepted);
        // Refused, the conversion goes on and its request takes the queue.
        ((await Requests()).Single().CompletedAt != null)
            .Should()
            .Be(!accepted);
    }

    [Fact]
    public async Task Open_WhileAnotherOpensUncommitted_WaitsAndIsRefused()
    {
        await using var one = _services.CreateAsyncScope();
        await using var two = _services.CreateAsyncScope();
        await using var first = await one
            .ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>()
            .Database.BeginTransactionAsync();
        await using var second = await two
            .ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>()
            .Database.BeginTransactionAsync();
        (await Open(one)).Should().NotBeNull();

        var waiting = Open(two);
        (await Task.WhenAny(waiting, Task.Delay(300))).Should().NotBe(waiting);
        await first.CommitAsync();

        (await waiting).Should().BeNull();
        await second.CommitAsync();
        (await Batches()).Should().ContainSingle();

        static Task<CusipConversionBatch> Open(AsyncServiceScope scope) =>
            scope
                .ServiceProvider.GetRequiredService<ICusipConversionBatches>()
                .Open(Cause, Limit, Counts, default);
    }

    [Fact]
    public async Task Renew_MovesTheTimeLimit_ButNeverPastSevenDaysFromTheStart()
    {
        var batch = await OpenWithFirstConversion();
        // PostgreSQL stores only microseconds, so use the same persisted start that Renew reads.
        var persistedStart = (await GetOpen()).StartedAt;
        var later = new CusipConversionBatchCounts(2, 3, 40_000);

        (await Renew(batch.Id, TimeSpan.FromHours(12), later)).Should().BeTrue();
        var renewed = await GetOpen();
        renewed.Counts.Should().Be(later);
        renewed.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddHours(12), TimeSpan.FromMinutes(1));

        (await Renew(batch.Id, TimeSpan.FromDays(20), later)).Should().BeTrue();
        (await GetOpen()).ExpiresAt.Should().Be(persistedStart.AddDays(7));

        await PassTimeLimit();
        (await Renew(batch.Id, Limit, later)).Should().BeFalse("an expired batch stays expired");
    }

    // The renewal was asked for in time, but a consumer held the batch until it had expired.
    [Fact]
    public async Task Renew_WaitingForAConsumerPastTheTimeLimit_LeavesTheBatchExpired()
    {
        var batch = await OpenWithFirstConversion();
        await Consume(_published.Single());
        await using var consumer = _services.CreateAsyncScope();
        await using var consuming = await BeginWithTheBatchLocked(consumer);
        var renewing = Renew(batch.Id, Limit, Counts);
        await WaitUntilBlocked(renewing);

        await SetTimeLimit(
            consumer.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
            DateTime.UtcNow
        );
        await consuming.CommitAsync();

        (await renewing).Should().BeFalse();
        (await GetOpen()).Should().BeNull();
        await Scan();
        (await Requests()).Should().ContainSingle().Which.CompletedAt.Should().NotBeNull();
    }

    // The renewal read the clock just before the limit and commits just after it.
    [Fact]
    public async Task Scan_WhileARenewalIsUncommitted_WaitsAndLeavesTheHeldRequest()
    {
        await OpenWithFirstConversion();
        await Consume(_published.Single());
        await PassTimeLimit();
        await using var opener = _services.CreateAsyncScope();
        await using var renewing = await BeginWithTheBatchLocked(opener);
        await SetTimeLimit(
            opener.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
            DateTime.UtcNow + Limit
        );

        var scanning = Scan();
        await WaitUntilBlocked(scanning);
        await renewing.CommitAsync();
        await scanning;

        (await GetOpen()).Should().NotBeNull();
        var held = (await Requests()).Should().ContainSingle().Subject;
        held.ScannedThrough.Should().BeNull();
        held.CompletedAt.Should().BeNull();
    }

    [Fact]
    public async Task Expiry_ReleasesEveryHeldRequest_WritesNoMarkerAndReportsOneError()
    {
        var batch = await OpenWithFirstConversion();
        await Convert(_second, SecondOld);
        foreach (var change in _published)
            await Consume(change);
        await PassTimeLimit();

        (await GetOpen()).Should().BeNull();
        (await WaitingFor(batch.Id)).Should().Be(Rescan);
        (await Close(batch.Id)).Should().BeFalse();
        await ReadMarker();
        await ReadMarker();
        await Scan();

        (await Markers()).Should().NotContain(ProcessedDataSet.RescanPendingFileName);
        (await Markers()).Should().Contain(Archive);
        (await Requests()).Should().OnlyContain(row => row.CompletedAt != null).And.HaveCount(2);
        var expired = (await Batches()).Single();
        expired.Phase.Should().Be(HoldingsReplayBatchPhase.Expired);
        expired.RequestsHeld.Should().Be(2);
        await using var db = fixture.CreateDbContext();
        var error = (await db.Set<Error>().ToListAsync()).Should().ContainSingle().Subject;
        error.Source.Should().Be(ErrorSource.HoldingsScraper);
        error.Message.Should().Contain(Cause);
    }

    [Fact]
    public async Task RepublishedEvent_AddsNoSecondRequestForANumberTheBatchHolds()
    {
        await OpenWithFirstConversion();
        var change = _published.Single();
        await Consume(change);
        var before = await Requests();

        await Consume(change);
        await Consume(change with { ChangedCusips = [FirstOld.ToLowerInvariant()] });
        (await Requests()).Should().BeEquivalentTo(before);

        await Consume(change with { ChangedCusips = [FirstOld, "037833100", "037833993"] });
        (await Requests())
            .Single(row => row.Id != before.Single().Id)
            .ChangedCusips.Should()
            .Contain("037833993")
            .And.NotContain(FirstOld);
    }

    [Fact]
    public async Task RepublishedEvents_ConsumedTogether_StoreOneRequest()
    {
        await OpenWithFirstConversion();
        var change = _published.Single();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Consume(change)));

        (await Requests()).Should().ContainSingle();
    }

    // A request made before the batch may be half scanned under the identities of that time.
    [Fact]
    public async Task EventOfTheBatch_IsNotCoveredByARequestOlderThanIt()
    {
        await SaveRequest(_first, DateTime.UtcNow.AddMinutes(-5), FirstOld);
        await OpenWithFirstConversion();

        await Consume(_published.Single());

        (await Requests()).Should().HaveCount(2);
    }

    [Fact]
    public async Task Notice_OnTheConvertedIssuersWhileOpen_AndOnEveryIssuerOnceTheMarkerStands()
    {
        var batch = await OpenWithFirstConversion();
        await Consume(_published.Single());
        await Scan();

        (await Notice(_first)).Should().Contain("being reconciled");
        (await Notice(_second)).Should().BeNull();
        (await Notice(_unrelated)).Should().BeNull();

        await Close(batch.Id);
        (await Notice(_unrelated)).Should().Contain("being reconciled");

        await ReadMarker();
        (await Notice(_first)).Should().Contain("being reconciled");
        (await Notice(_unrelated)).Should().BeNull();
    }

    private async Task<CusipConversionBatch> OpenWithFirstConversion()
    {
        CusipConversionBatch opened = null;
        await Convert(
            _first,
            FirstOld,
            async batches => opened = await batches.Open(Cause, Limit, Counts, default)
        );
        return opened;
    }

    // Converts one number as a pass does, with what the pass does in that transaction.
    private Task Convert(
        EquityIssuer issuer,
        string cusip,
        Func<ICusipConversionBatches, Task> inTransaction = null
    ) =>
        In(async services =>
        {
            var result = await services
                .GetRequiredService<EquityIdentityManager>()
                .ConvertProvenPredecessors(
                    issuer.Id,
                    ruleVersion: 1,
                    async _ =>
                    {
                        if (inTransaction != null)
                            await inTransaction(
                                services.GetRequiredService<ICusipConversionBatches>()
                            );
                        return
                        [
                            new ProvenPredecessor(
                                "OLD",
                                cusip,
                                null,
                                null,
                                CusipHandoverProof.OwnRecord,
                                null,
                                null
                            ),
                        ];
                    }
                );
            result.Should().Be(PredecessorConversionResult.Converted);
        });

    private Task Consume(StockCusipChanged change)
    {
        var context = Substitute.For<ConsumeContext<StockCusipChanged>>();
        context.MessageId.Returns(Guid.NewGuid());
        context.Message.Returns(change);
        return In(services =>
            services.GetRequiredService<StockCusipChangedConsumer>().Consume(context)
        );
    }

    private static StockCusipChanged Changed(EquityIssuer issuer, string cusip) =>
        new(issuer.Id, "TEST", null, null, [cusip]);

    private Task Scan() =>
        In(services =>
            services
                .GetRequiredService<HoldingsCusipRescanService>()
                .Scan(new DateOnly(2020, 1, 1), default)
        );

    private Task Audit() =>
        In(services =>
            services
                .GetRequiredService<HoldingsArchiveCoverageService>()
                .AuditLatest(new DateOnly(2020, 1, 1), default)
        );

    // Each call stands for a new process: nothing but the database carries over.
    private Task ReadMarker() => Worker().ApplyPendingCusipRescan(default);

    private HoldingsScraperWorker Worker() =>
        new(
            NullLogger<HoldingsScraperWorker>.Instance,
            _services.GetRequiredService<IServiceScopeFactory>(),
            _services.GetRequiredService<ErrorReporter>(),
            Options.Create(new WorkerOptions()),
            new ConfigurationBuilder().Build(),
            _signal
        );

    private Task<string> WaitingFor() =>
        In<ICusipConversionGate, string>(gate => gate.WaitingFor(default));

    private Task<string> WaitingFor(Guid batchId) =>
        In<ICusipConversionGate, string>(gate => gate.WaitingFor(batchId, default));

    private Task<CusipConversionBatch> GetOpen() =>
        In<ICusipConversionBatches, CusipConversionBatch>(batches => batches.GetOpen(default));

    private Task<bool> Renew(Guid id, TimeSpan limit, CusipConversionBatchCounts counts) =>
        In<ICusipConversionBatches, bool>(batches => batches.Renew(id, limit, counts, default));

    private Task<bool> Close(Guid id) =>
        In<ICusipConversionBatches, bool>(batches => batches.Close(id, default));

    private Task<string> Notice(EquityIssuer issuer) =>
        In<HoldingsImportCoverage, string>(coverage =>
            coverage.GetIncompleteReason(Quarter, issuer.Id)
        );

    // What the walk leaves once it imported the archive.
    private Task SaveImported() =>
        Save(
            new ProcessedDataSet
            {
                FileName = Archive,
                ParserVersion = ProcessedDataSet.CurrentParserVersion,
            },
            new ProcessedDataSet { FileName = ProcessedDataSet.RealtimeReplayPendingFileName }
        );

    private async Task SettleSweep()
    {
        await Worker().ApplyPendingRealtimeReplay(default);
        await using var db = fixture.CreateDbContext();
        await db.Set<RealtimeSweepState>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.SweptThrough, DateOnly.FromDateTime(DateTime.UtcNow))
            );
    }

    private async Task PassTimeLimit()
    {
        await using var db = fixture.CreateDbContext();
        await SetTimeLimit(db, DateTime.UtcNow.AddSeconds(-1));
    }

    private static Task SetTimeLimit(EquiblesFinancialDbContext db, DateTime expiresAt) =>
        db.Set<HoldingsReplayBatch>()
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ExpiresAt, expiresAt));

    private static async Task<IDbContextTransaction> BeginWithTheBatchLocked(
        AsyncServiceScope scope
    )
    {
        var batches = scope.ServiceProvider.GetRequiredService<HoldingsReplayBatchRepository>();
        var transaction = await batches.CreateTransaction(IsolationLevel.ReadCommitted);
        await batches.LockUnfinished(default);
        return transaction;
    }

    // Returns early when the work ends without waiting, which the caller's assertions then report.
    private async Task WaitUntilBlocked(Task work)
    {
        await using var db = fixture.CreateDbContext();
        while (
            !work.IsCompleted
            && await db
                .Database.SqlQueryRaw<int>(
                    """
                    SELECT count(*)::int AS "Value" FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock'
                    """
                )
                .SingleAsync() == 0
        )
            await Task.Delay(20);
    }

    private async Task<Guid> SaveRequest(
        EquityIssuer issuer,
        DateTime requestedAt,
        string cusip = "02079K909"
    )
    {
        var request = Request(issuer, requestedAt, cusip);
        await Save(request);
        return request.Id;
    }

    private static HoldingsCusipRescan Request(
        EquityIssuer issuer,
        DateTime requestedAt,
        string cusip
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            ChangedCusips = [cusip],
            AffectedIssuerIds = [issuer.Id],
            RequestedAt = requestedAt,
            ScanRuleVersion = HoldingsCusipRescanService.ScanRuleVersion,
        };

    private async Task<bool> IsSignalled()
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        try
        {
            await _signal.WaitAsync(wait.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task TakeSignal() => (await IsSignalled()).Should().BeTrue();

    private async Task<List<HoldingsCusipRescan>> Requests()
    {
        await using var db = fixture.CreateDbContext();
        return await db.Set<HoldingsCusipRescan>().AsNoTracking().ToListAsync();
    }

    private async Task<List<HoldingsImportFailure>> Failures()
    {
        await using var db = fixture.CreateDbContext();
        return await db.Set<HoldingsImportFailure>().AsNoTracking().ToListAsync();
    }

    private async Task<List<HoldingsReplayBatch>> Batches()
    {
        await using var db = fixture.CreateDbContext();
        return await db.Set<HoldingsReplayBatch>().AsNoTracking().ToListAsync();
    }

    private async Task<List<string>> Markers()
    {
        await using var db = fixture.CreateDbContext();
        return await db.Set<ProcessedDataSet>().Select(row => row.FileName).ToListAsync();
    }

    private async Task Save(params object[] rows)
    {
        await using var db = fixture.CreateDbContext();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private async Task In(Func<IServiceProvider, Task> work)
    {
        await using var scope = _services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    private async Task<TResult> In<TService, TResult>(Func<TService, Task<TResult>> work)
    {
        await using var scope = _services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private static HoldingsReplayBatch Batch(DateTime startedAt, HoldingsReplayBatchPhase phase) =>
        new()
        {
            Cause = "An earlier batch",
            Phase = phase,
            StartedAt = startedAt,
            ExpiresAt = startedAt + Limit,
            ClosedAt = phase == HoldingsReplayBatchPhase.Expired ? null : DateTime.UtcNow,
        };

    private static EquityListingCusipEvidence Claim(EquityIssuer issuer, string cusip) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            ListedTicker = "OLD",
            Cusip = cusip,
        };

    private static RealtimeSweepState Swept(string worker) =>
        new()
        {
            WorkerName = worker,
            SweptThrough = DateOnly.FromDateTime(DateTime.UtcNow),
            UpdatedAt = DateTime.UtcNow,
        };

    private static MemoryStream Source(string filedCusip)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("INFOTABLE.tsv").Open()))
                writer.Write(
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + $"other\t{filedCusip}\tSH\t\t100\t5000\n"
                );
            using (var writer = new StreamWriter(archive.CreateEntry("SUBMISSION.tsv").Open()))
                writer.Write(
                    "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                        + "other\t0000456\t01-FEB-2023\t31-DEC-2022\t13F-HR\n"
                );
            using (var writer = new StreamWriter(archive.CreateEntry("COVERPAGE.tsv").Open()))
                writer.Write(
                    "ACCESSION_NUMBER\tISAMENDMENT\tFILINGMANAGER_NAME\nother\tN\tSource manager\n"
                );
        }
        stream.Position = 0;
        return stream;
    }
}
