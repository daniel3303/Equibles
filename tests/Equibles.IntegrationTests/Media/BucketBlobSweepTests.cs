using System.Text.Json;
using System.Text.Json.Serialization;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic.Configuration;
using Equibles.Media.BusinessLogic.Storage;
using Equibles.Media.BusinessLogic.Storage.Objects;
using Equibles.Media.Data.Models;
using Equibles.Media.HostedService;
using Equibles.Media.HostedService.Configuration;
using Equibles.Media.HostedService.Models;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Media;

/// <summary>
/// The deletion sweep on a store kept in a bucket, against real Postgres and a bucket that
/// keeps versions: a blob no row names is trashed by a removal the bucket can undo, a trashed
/// blob a row names is restored, the rolling reconciliation covers one slice of the shard space
/// a run, and nothing is ever removed from a bucket that keeps no versions.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class BucketBlobSweepTests : ParadeDbMcpTestBase
{
    private static readonly JsonSerializerOptions StateJson = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly DateTime Old = DateTime.UtcNow.AddDays(-3);

    private readonly FakeObjectStore _bucket = new();

    public BucketBlobSweepTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private sealed class TestSweepWorker : BlobDeletionSweepWorker
    {
        public TestSweepWorker(
            IServiceScopeFactory scopeFactory,
            IOptions<FileStorageOptions> storageOptions,
            IOptions<BlobSweepOptions> sweepOptions
        )
            : base(
                scopeFactory,
                storageOptions,
                sweepOptions,
                NullLogger<BlobDeletionSweepWorker>()
            ) { }

        // Save after every settled batch, so an interruption's saved position is exact.
        protected override TimeSpan CheckpointInterval => TimeSpan.Zero;

        public int ChunkSize { get; init; } = 2000;

        protected override int BucketChunkSize => ChunkSize;
    }

    /// <summary>Answers each single-hash check from a script and each batch check as unreferenced.</summary>
    private sealed class ScriptedReferenceChecker(
        Func<int, bool> isReferencedOnCall,
        CancellationTokenSource cancelOnBatch = null,
        int cancelOnBatchNumber = 1
    ) : IBlobReferenceChecker
    {
        private int _calls;
        private int _batches;

        public Task<bool> IsReferenced(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult(isReferencedOnCall(++_calls));

        public Task<IReadOnlySet<string>> GetReferenced(
            IReadOnlyCollection<string> contentHashes,
            CancellationToken cancellationToken
        )
        {
            if (++_batches >= cancelOnBatchNumber)
            {
                cancelOnBatch?.Cancel();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        }
    }

    private ServiceProvider CreateServices(
        IBlobReferenceChecker checker = null,
        EquiblesFinancialDbContext dbContext = null
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<EquiblesFinancialDbContext>(_ => dbContext ?? Fixture.CreateDbContext());
        services.AddSingleton<IObjectStore>(_bucket);
        if (checker == null)
        {
            services.AddScoped<IBlobReferenceChecker, FinancialBlobReferenceChecker>();
        }
        else
        {
            services.AddScoped<IBlobReferenceChecker>(_ => checker);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>A database that cannot answer for one hash, and names the given ones in a batch.</summary>
    private sealed class FailingQueueChecker(Exception failure, params string[] named)
        : IBlobReferenceChecker
    {
        public Task<bool> IsReferenced(string contentHash, CancellationToken cancellationToken) =>
            throw failure;

        public Task<IReadOnlySet<string>> GetReferenced(
            IReadOnlyCollection<string> contentHashes,
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlySet<string>>(named.Intersect(contentHashes).ToHashSet());
    }

    /// <summary>Runs a step inside each check, and names the given hashes in a batch.</summary>
    private sealed class HookedReferenceChecker(
        Func<Task> onCheck = null,
        Func<Task> onBatch = null,
        params string[] named
    ) : IBlobReferenceChecker
    {
        public async Task<bool> IsReferenced(
            string contentHash,
            CancellationToken cancellationToken
        )
        {
            await (onCheck?.Invoke() ?? Task.CompletedTask);
            return false;
        }

        public async Task<IReadOnlySet<string>> GetReferenced(
            IReadOnlyCollection<string> contentHashes,
            CancellationToken cancellationToken
        )
        {
            await (onBatch?.Invoke() ?? Task.CompletedTask);
            return named.Intersect(contentHashes).ToHashSet();
        }
    }

    private static TestSweepWorker CreateWorker(
        ServiceProvider provider,
        string root = null,
        bool includeAudio = true,
        int chunkSize = 2000
    ) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(
                new FileStorageOptions
                {
                    Enabled = true,
                    RootPath = root,
                    ObjectStore = new ObjectStoreOptions { Enabled = true },
                }
            ),
            Options.Create(
                new BlobSweepOptions
                {
                    Enabled = true,
                    GraceHours = 0,
                    ReconciliationIncludesAudioTier = includeAudio,
                }
            )
        )
        {
            ChunkSize = chunkSize,
        };

    private static string Hash(string shard, string tail = "abcd") =>
        shard + new string('0', 58) + tail;

    private static string Key(string shard, string tail = "abcd", string tier = "blob") =>
        $"{tier}/sha256/{shard}/00/{Hash(shard, tail)}";

    private string Seed(
        string shard,
        string tail = "abcd",
        string tier = "blob",
        DateTime? at = null
    )
    {
        var key = Key(shard, tail, tier);
        _bucket.Seed(key, "bytes"u8.ToArray(), at ?? Old);
        return key;
    }

    private static File RowFor(string key) =>
        new()
        {
            Name = "kept",
            Extension = "gz",
            ContentType = "application/gzip",
            StorageProvider = StorageProvider.FileSystem,
            ContentHash = BucketBlobSweep.HashOf(key),
            RelativePath = key,
        };

    private static PendingBlobDeletion Queued(
        string key,
        string hashOfKey = null,
        DateTime? at = null
    ) =>
        new()
        {
            ContentHash = BucketBlobSweep.HashOf(hashOfKey ?? key),
            RelativePath = key,
            QueuedAt = at ?? Old,
        };

    // Inside the six-hour floor the sweep clamps the grace window to.
    private static DateTime InGrace => DateTime.UtcNow.AddHours(-1);

    // Shards 0x00 and 0x07 are slot 0, the one after slot 6.
    private Task NextRunReconcilesSlotZero() =>
        SaveState(
            new BlobSweepState { LastCompletedAt = DateTime.UtcNow.AddDays(-2), LastSlot = 6 }
        );

    // A lookup that times out cancels itself while the worker keeps running.
    private static Exception LookupFailure(bool timesOut) =>
        timesOut
            ? new TaskCanceledException("The lookup timed out.")
            : new InvalidOperationException("The database did not answer.");

    private Task SaveState(BlobSweepState state) =>
        _bucket.Put(
            BucketBlobSweep.StateKey,
            JsonSerializer.SerializeToUtf8Bytes(state, StateJson)
        );

    private async Task<BlobSweepState> LoadState() =>
        JsonSerializer.Deserialize<BlobSweepState>(
            await _bucket.Get(BucketBlobSweep.StateKey),
            StateJson
        );

    private async Task<int> QueueRows()
    {
        await using var verify = Fixture.CreateDbContext();
        return await verify.Set<PendingBlobDeletion>().CountAsync();
    }

    [Fact]
    public async Task QueuedBlobs_AreTrashedOnlyWhenNoRowNamesThem_AndTheRootOnDiskIsLeftAlone()
    {
        var unreferenced = Seed("aa");
        var stillNamed = Seed("bb");
        DbContext.Add(RowFor(stillNamed));
        DbContext.AddRange(Queued(unreferenced), Queued(stillNamed));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // The disk store's own sweep would trash this old, unreferenced file.
        var root = Path.Combine(
            Path.GetTempPath(),
            "eq-bucket-sweep-" + Guid.NewGuid().ToString("N")
        );
        var onDisk = Path.Combine(root, Key("cc").Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(onDisk));
        await System.IO.File.WriteAllBytesAsync(onDisk, "disk"u8.ToArray());
        System.IO.File.SetLastWriteTimeUtc(onDisk, Old);
        try
        {
            await using var provider = CreateServices();

            var wait = await CreateWorker(provider, root).SweepBucketIfDue(CancellationToken.None);

            _bucket.IsTrashed(unreferenced).Should().BeTrue();
            _bucket.IsLive(stillNamed).Should().BeTrue();
            (await QueueRows()).Should().Be(0);
            wait.Should().Be(TimeSpan.FromHours(24));
            System.IO.File.Exists(onDisk).Should().BeTrue();
            Directory.GetFileSystemEntries(root).Should().ContainSingle();

            // The removal is one the bucket can undo: the bytes come back.
            (await _bucket.Restore(unreferenced))
                .Should()
                .BeTrue();
            (await _bucket.Get(unreferenced)).Should().Equal("bytes"u8.ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // An identical save can see the object, upload nothing and commit its row just after the
    // sweep's first check; the check after the removal gives that row its blob back.
    [Fact]
    public async Task ARowThatAppearsBetweenTheCheckAndTheRemoval_GetsItsBlobBack()
    {
        var key = Seed("aa");
        DbContext.Add(Queued(key));
        await DbContext.SaveChangesAsync();
        await using var provider = CreateServices(new ScriptedReferenceChecker(call => call > 1));

        await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        _bucket.IsLive(key).Should().BeTrue();
        (await QueueRows()).Should().Be(0);
    }

    // A row that committed after the re-check finds its blob trashed; every run restores what a
    // row names, in every shard and tier, long before the bucket expires the old version.
    [Fact]
    public async Task ATrashedBlobARowNames_IsRestoredByTheNextRun()
    {
        var named = Seed("ee", tier: "audio");
        var unnamed = Seed("ef");
        await _bucket.Trash(named);
        await _bucket.Trash(unnamed);
        DbContext.Add(RowFor(named));
        await DbContext.SaveChangesAsync();
        await using var provider = CreateServices();

        await CreateWorker(provider, includeAudio: false).SweepBucketIfDue(CancellationToken.None);

        _bucket.IsLive(named).Should().BeTrue();
        _bucket.IsTrashed(unnamed).Should().BeTrue();
    }

    [Fact]
    public async Task Reconciliation_TrashesOnlyOldUnreferencedBlobsOfTheRunsSlice()
    {
        // Shards 0x00 and 0x07 are slot 0, the one after slot 6; shard 0x01 is slot 1.
        var orphan = Seed("00");
        var young = Seed("00", tail: "abce", at: DateTime.UtcNow);
        var named = Seed("07");
        var otherSlice = Seed("01");
        var audio = Seed("00", tier: "audio");
        _bucket.Seed("bulk-downloads/v1/prices/2026.csv.gz", "csv"u8.ToArray(), Old);
        DbContext.Add(RowFor(named));
        await DbContext.SaveChangesAsync();
        await SaveState(
            new BlobSweepState { LastCompletedAt = DateTime.UtcNow.AddDays(-2), LastSlot = 6 }
        );
        await using var provider = CreateServices();

        await CreateWorker(provider, includeAudio: false).SweepBucketIfDue(CancellationToken.None);

        _bucket.IsTrashed(orphan).Should().BeTrue();
        _bucket.IsLive(young).Should().BeTrue();
        _bucket.IsLive(named).Should().BeTrue();
        _bucket.IsLive(otherSlice).Should().BeTrue();
        _bucket.IsLive(audio).Should().BeTrue();
        _bucket.IsLive("bulk-downloads/v1/prices/2026.csv.gz").Should().BeTrue();
        var state = await LoadState();
        state.Run.Should().BeNull();
        state.LastSlot.Should().Be(0);
        state.LastCompletedAt.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));
    }

    // Without versions a removal destroys the bytes, so the sweep removes nothing at all.
    // A bucket filled from a copy of the disk root may hold the disk sweep's state file, whose
    // position is a folder path: the bucket sweep must never resume from it.
    [Fact]
    public async Task TheDiskSweepsStateFileInTheBucket_IsNotTheBucketSweepsState()
    {
        var orphan = Seed("00");
        await SaveState(
            new BlobSweepState { LastCompletedAt = DateTime.UtcNow.AddDays(-2), LastSlot = 6 }
        );
        // Written last: were the two keys one, this would be the state the run resumes from.
        await _bucket.Put(
            BlobSweepStateStore.FileName,
            JsonSerializer.SerializeToUtf8Bytes(
                new BlobSweepState
                {
                    LastSlot = 6,
                    Run = new BlobSweepRun
                    {
                        StartedAt = DateTime.UtcNow,
                        Slot = 0,
                        Phase = BlobSweepPhase.Reconcile,
                        Position = "blob/sha256/zz",
                    },
                },
                StateJson
            )
        );
        await using var provider = CreateServices(new ScriptedReferenceChecker(_ => false));

        await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        _bucket.IsTrashed(orphan).Should().BeTrue();
    }

    [Fact]
    public async Task ABucketThatKeepsNoVersions_IsNeverSwept()
    {
        _bucket.Versioned = false;
        var key = Seed("aa");
        DbContext.Add(Queued(key));
        await DbContext.SaveChangesAsync();
        await using var provider = CreateServices();

        var sweep = () => CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        await sweep.Should().ThrowAsync<InvalidOperationException>();
        _bucket.IsLive(key).Should().BeTrue();
        (await QueueRows()).Should().Be(1);
    }

    // The references checked are the queued hash's; a path that holds another hash's bytes
    // would be trashed on the wrong blob's evidence.
    [Fact]
    public async Task AQueueRowWhosePathIsNotItsHashsBlob_TrashesNothing()
    {
        var other = Seed("bb");
        DbContext.Add(RowFor(other));
        DbContext.Add(Queued(other, hashOfKey: Key("aa")));
        await DbContext.SaveChangesAsync();
        await using var provider = CreateServices();

        await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        _bucket.IsLive(other).Should().BeTrue();
        (await QueueRows()).Should().Be(0);
    }

    [Fact]
    public async Task ARunInsideTheInterval_StartsNoNewRun()
    {
        var key = Seed("aa");
        DbContext.Add(Queued(key));
        await DbContext.SaveChangesAsync();
        await SaveState(
            new BlobSweepState { LastCompletedAt = DateTime.UtcNow.AddHours(-1), LastSlot = 2 }
        );
        await using var provider = CreateServices();

        var wait = await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        wait.Should().BeCloseTo(TimeSpan.FromHours(23), TimeSpan.FromMinutes(1));
        _bucket.IsLive(key).Should().BeTrue();
        (await QueueRows()).Should().Be(1);
    }

    // A batch of keys shares one reference query, so no key becomes the saved position before
    // its batch is settled; the next run lists again from the last settled key.
    [Fact]
    public async Task AnInterruptedRun_RedoesItsUnsettledBatch_AndASavedPositionIsResumedAfter()
    {
        var orphans = new[] { Seed("00"), Seed("07") };
        await SaveState(
            new BlobSweepState { LastCompletedAt = DateTime.UtcNow.AddDays(-2), LastSlot = 6 }
        );

        using var shutdown = new CancellationTokenSource();
        await using (
            var provider = CreateServices(new ScriptedReferenceChecker(_ => false, shutdown))
        )
        {
            var sweep = () => CreateWorker(provider).SweepBucketIfDue(shutdown.Token);
            await sweep.Should().ThrowAsync<OperationCanceledException>();
        }

        orphans.Should().OnlyContain(orphan => _bucket.IsLive(orphan));
        var interrupted = (await LoadState()).Run;
        interrupted.Slot.Should().Be(0);
        interrupted.Position.Should().BeNull();

        // A run that had settled the first orphan's key resumes after it.
        interrupted.Position = orphans[0];
        await SaveState(new BlobSweepState { LastSlot = 6, Run = interrupted });
        await using (var provider = CreateServices(new ScriptedReferenceChecker(_ => false)))
        {
            await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);
        }

        _bucket.Listings.Should().EndWith(orphans[0]);
        _bucket.IsLive(orphans[0]).Should().BeTrue();
        _bucket.IsTrashed(orphans[1]).Should().BeTrue();
        (await LoadState()).Run.Should().BeNull();
    }

    // The position the sweep itself saves is the last key of a settled batch, never a key of
    // the batch a stop cut short: resuming after an unsettled key would skip its check for good.
    [Fact]
    public async Task AStopInTheSecondBatch_SavesTheFirstBatchsLastKey_AndTheNextRunResumesAfterIt()
    {
        var orphans = new[] { Seed("00"), Seed("07") };
        await SaveState(
            new BlobSweepState { LastCompletedAt = DateTime.UtcNow.AddDays(-2), LastSlot = 6 }
        );

        using var shutdown = new CancellationTokenSource();
        await using (
            var provider = CreateServices(
                new ScriptedReferenceChecker(_ => false, shutdown, cancelOnBatchNumber: 2)
            )
        )
        {
            var sweep = () => CreateWorker(provider, chunkSize: 1).SweepBucketIfDue(shutdown.Token);
            await sweep.Should().ThrowAsync<OperationCanceledException>();
        }

        _bucket.IsTrashed(orphans[0]).Should().BeTrue();
        _bucket.IsLive(orphans[1]).Should().BeTrue();
        (await LoadState()).Run.Position.Should().Be(orphans[0]);

        await using (var provider = CreateServices(new ScriptedReferenceChecker(_ => false)))
        {
            await CreateWorker(provider, chunkSize: 1).SweepBucketIfDue(CancellationToken.None);
        }

        _bucket.Listings.Should().EndWith(orphans[0]);
        _bucket.IsTrashed(orphans[1]).Should().BeTrue();
        (await LoadState()).Run.Should().BeNull();
    }

    // The bucket expires a trashed blob on its own clock, so the pass that restores what rows
    // name must run even when the deletion queue cannot be worked; the failure is still reported.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQueueThatCannotBeWorked_DoesNotHoldBackTheRestores_AndIsStillReported(
        bool timesOut
    )
    {
        var failure = LookupFailure(timesOut);
        var named = Seed("ee");
        var queued = Seed("ef");
        await _bucket.Trash(named);
        DbContext.Add(Queued(queued));
        await DbContext.SaveChangesAsync();
        // Slot 0 leaves the queued blob's shard out of this run's reconciliation.
        await SaveState(
            new BlobSweepState { LastCompletedAt = DateTime.UtcNow.AddDays(-2), LastSlot = 6 }
        );
        await using var provider = CreateServices(
            new FailingQueueChecker(failure, BucketBlobSweep.HashOf(named))
        );

        var sweep = () => CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        (await sweep.Should().ThrowAsync<InvalidOperationException>())
            .Which.InnerException.Should()
            .BeSameAs(failure);
        _bucket.IsLive(named).Should().BeTrue();
        _bucket.IsLive(queued).Should().BeTrue();
        (await QueueRows()).Should().Be(1);
        (await LoadState()).Run.Should().BeNull();
    }

    [Fact]
    public async Task Reconciliation_KeepsALiveBlobInGrace_AndRestoresNoTrashedOneForIt()
    {
        var inGrace = Seed("00");
        var expired = Seed("00", tail: "abce");
        var neverQueued = Seed("07");
        var trashedInGrace = Seed("07", tail: "abce");
        await _bucket.Trash(trashedInGrace);
        DbContext.AddRange(
            Queued(inGrace, at: InGrace),
            Queued(expired),
            Queued(trashedInGrace, at: InGrace)
        );
        await DbContext.SaveChangesAsync();
        await NextRunReconcilesSlotZero();
        await using var provider = CreateServices();

        await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        _bucket.IsLive(inGrace).Should().BeTrue();
        _bucket.IsTrashed(expired).Should().BeTrue();
        _bucket.IsTrashed(neverQueued).Should().BeTrue();
        _bucket.IsTrashed(trashedInGrace).Should().BeTrue();
        (await QueueRows()).Should().Be(2);
    }

    // The delete commits while the re-check reads the live rows, so only a read of the queue
    // that comes after it sees the entry.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeletionQueuedDuringTheRecheck_GetsItsBlobBack(bool trashedByTheQueue)
    {
        var key = Seed("00");
        if (trashedByTheQueue)
        {
            DbContext.Add(Queued(key));
            await DbContext.SaveChangesAsync();
        }

        await NextRunReconcilesSlotZero();
        var raced = false;
        await using var provider = CreateServices(
            new HookedReferenceChecker(async () =>
            {
                if (!raced && _bucket.IsTrashed(key))
                {
                    raced = true;
                    await using var racing = Fixture.CreateDbContext();
                    racing.Add(Queued(key, at: DateTime.UtcNow));
                    await racing.SaveChangesAsync();
                }
            })
        );

        await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        raced.Should().BeTrue();
        _bucket.IsLive(key).Should().BeTrue();
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<PendingBlobDeletion>().CountAsync(p => p.QueuedAt > InGrace))
            .Should()
            .Be(1);
    }

    // The same bytes may sit in two tiers, and the newer entry names only one of them.
    [Fact]
    public async Task AnExpiredQueueEntryWithANewerOneInGrace_WaitsForTheNewerOneToExpire()
    {
        var blob = Seed("01");
        var audio = Seed("01", tier: "audio");
        var newer = Queued(blob, at: InGrace);
        DbContext.AddRange(Queued(blob), Queued(audio), newer);
        await DbContext.SaveChangesAsync();
        await NextRunReconcilesSlotZero();
        await using var provider = CreateServices();

        await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        _bucket.IsLive(blob).Should().BeTrue();
        _bucket.IsLive(audio).Should().BeTrue();
        await using (var verify = Fixture.CreateDbContext())
        {
            (await verify.Set<PendingBlobDeletion>().AnyAsync(p => p.Id == newer.Id))
                .Should()
                .BeTrue();
        }

        newer.QueuedAt = Old;
        await DbContext.SaveChangesAsync();
        await NextRunReconcilesSlotZero();

        await CreateWorker(provider).SweepBucketIfDue(CancellationToken.None);

        _bucket.IsTrashed(blob).Should().BeTrue();
        _bucket.IsTrashed(audio).Should().BeTrue();
        (await QueueRows()).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecheckThatFails_RestoresItsBlob_AndDoesNotHoldBackTheRestores(bool timesOut)
    {
        var failure = LookupFailure(timesOut);
        var orphan = Seed("00");
        var named = Seed("ee");
        await _bucket.Trash(named);
        await NextRunReconcilesSlotZero();
        await using var provider = CreateServices(
            new HookedReferenceChecker(
                onCheck: () => _bucket.IsTrashed(orphan) ? throw failure : Task.CompletedTask,
                named: BucketBlobSweep.HashOf(named)
            )
        );

        var sweep = () =>
            CreateWorker(provider, chunkSize: 1).SweepBucketIfDue(CancellationToken.None);

        (await sweep.Should().ThrowAsync<InvalidOperationException>())
            .Which.InnerException.Should()
            .BeSameAs(failure);
        _bucket.IsLive(orphan).Should().BeTrue();
        _bucket.IsLive(named).Should().BeTrue();
        (await LoadState()).Run.Should().BeNull();
    }

    [Fact]
    public async Task AStopDuringTheRecheck_RestoresItsBlob_AndEndsTheRunAtOnce()
    {
        var orphan = Seed("00");
        var named = Seed("ee");
        await _bucket.Trash(named);
        await NextRunReconcilesSlotZero();
        using var shutdown = new CancellationTokenSource();
        await using var provider = CreateServices(
            new HookedReferenceChecker(
                onCheck: () =>
                {
                    if (_bucket.IsTrashed(orphan))
                    {
                        shutdown.Cancel();
                    }

                    shutdown.Token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                },
                named: BucketBlobSweep.HashOf(named)
            )
        );

        var sweep = () => CreateWorker(provider, chunkSize: 1).SweepBucketIfDue(shutdown.Token);

        await sweep.Should().ThrowAsync<OperationCanceledException>();
        _bucket.IsLive(orphan).Should().BeTrue();
        _bucket.IsTrashed(named).Should().BeTrue();
        (await LoadState()).Run.Should().NotBeNull();
    }

    [Fact]
    public async Task AQueueThatCannotBeReadDuringTheListing_TrashesNothing_AndRestoresStillRun()
    {
        var orphan = Seed("00");
        var named = Seed("ee");
        await _bucket.Trash(named);
        await NextRunReconcilesSlotZero();
        // Gone after the queue pass, so every later read of the queue fails.
        var dbContext = Fixture.CreateDbContext();
        await using var provider = CreateServices(
            new HookedReferenceChecker(
                onBatch: async () => await dbContext.DisposeAsync(),
                named: BucketBlobSweep.HashOf(named)
            ),
            dbContext
        );

        var sweep = () =>
            CreateWorker(provider, chunkSize: 1).SweepBucketIfDue(CancellationToken.None);

        (
            await sweep.Should().ThrowAsync<InvalidOperationException>()
        ).WithInnerException<ObjectDisposedException>();
        _bucket.IsLive(orphan).Should().BeTrue();
        _bucket.IsLive(named).Should().BeTrue();
        (await LoadState()).Run.Should().BeNull();
    }
}
