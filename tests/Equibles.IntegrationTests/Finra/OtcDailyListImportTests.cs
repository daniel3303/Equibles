using Equibles.Finra.BusinessLogic;
using Equibles.Finra.BusinessLogic.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Finra;

[Collection(ParadeDbCollection.Name)]
public class OtcDailyListImportTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly AsOf = new(2026, 3, 5);
    private static readonly FixedClock Clock = new(
        new DateTimeOffset(2026, 3, 7, 0, 15, 0, TimeSpan.Zero)
    );
    private static readonly string Scope = OtcDailyListResolver.FullHistoryScope;

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task DisabledImport_DoesNotRequestAnyPage()
    {
        var client = Substitute.For<IFinraClient>();
        await using var db = fixture.CreateNativeDbContext();
        await Importer(client, new FinraDailyListRepository(db), enabled: false).Import();
        await client.DidNotReceiveWithAnyArgs().GetOtcDailyListPage(default, default, default);
        (await db.Set<FinraDailyListHead>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task EmptyAtomicResponse_ReusesGenerationAndRecordsZeroCoverage()
    {
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 0);
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(client, repository);

        await importer.Import();
        await importer.Import();

        var head = await repository.Read(Scope, default);
        head.Generation.Should().Be(1);
        head.VerifiedThrough.Should().Be(AsOf);
        head.Snapshot.SourceTotal.Should().Be(0);
        head.Snapshot.ReceivedTotal.Should().Be(0);
        head.Snapshot.PageManifestJson.Should()
            .Contain("\"Total\":0")
            .And.Contain("\"Filters\":[]");
        (await db.Set<FinraDailyListSnapshot>().CountAsync()).Should().Be(1);
        var resolver = new OtcDailyListResolver(repository, Clock);
        var result = await resolver.Resolve(["TESTA"], AsOf);
        result["TESTA"].Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        result["TESTA"].Candidates.Should().BeEmpty();

        var stale = new OtcDailyListResolver(
            repository,
            new FixedClock(Clock.GetUtcNow().AddDays(4))
        );
        var staleResult = await stale.Resolve(["TESTA"], AsOf);
        staleResult["TESTA"].Coverage.Should().Be(OtcDailyListCoverage.Stale);
        staleResult["TESTA"].VerifiedThrough.Should().BeNull();
    }

    [Theory]
    [InlineData(2, 4, "1", false)] // same total and schema cannot establish a common source view
    [InlineData(2, 5, "1", false)]
    [InlineData(2, 4, "2", false)]
    [InlineData(3, 4, "1", false)]
    [InlineData(2, 4, "1", true)]
    public async Task PartialFirstPage_ContinuesByReceivedCountButNeverPromotes(
        int returnedOffset,
        int returnedTotal,
        string schema,
        bool repeatKey
    )
    {
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 4, Row(1), Row(2));
        client
            .GetOtcDailyListPage(Arg.Is(2), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                new FinraDailyListPage(
                    returnedOffset,
                    returnedTotal,
                    schema,
                    null,
                    [Row(repeatKey ? 2 : 3), Row(4)]
                )
            );
        await using var db = fixture.CreateNativeDbContext();

        await Importer(client, new FinraDailyListRepository(db)).Import();

        await client.Received(1).GetOtcDailyListPage(2, 5000, Arg.Any<CancellationToken>());
        (await db.Set<FinraDailyListSnapshot>().CountAsync()).Should().Be(0);
        (await db.Set<FinraDailyListHead>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ZeroProgress_DoesNotCompleteAPartialCapture()
    {
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 3, Row(1));
        Page(client, 1, 3);
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);

        await Importer(client, repository).Import();

        await client.Received(1).GetOtcDailyListPage(1, 5000, Arg.Any<CancellationToken>());
        (await repository.Read(Scope, default)).Should().BeNull();
    }

    [Fact]
    public async Task PayloadLimit_RetriesSameOffsetWithSmallerLimit()
    {
        var client = Substitute.For<IFinraClient>();
        client
            .GetOtcDailyListPage(0, 5000, Arg.Any<CancellationToken>())
            .Returns(_ =>
                Task.FromException<FinraDailyListPage>(
                    new HttpRequestException(
                        "synthetic",
                        null,
                        System.Net.HttpStatusCode.RequestEntityTooLarge
                    )
                )
            );
        client
            .GetOtcDailyListPage(0, 2500, Arg.Any<CancellationToken>())
            .Returns(new FinraDailyListPage(0, 1, "1", null, [Row(1)]));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);

        await Importer(client, repository).Import();

        var result = await repository.Read(Scope, default);
        result.Snapshot.Entries.Should().ContainSingle();
        result.Snapshot.PageManifestJson.Should().Contain("\"Limit\":2500");
    }

    [Fact]
    public async Task InterruptedReplacement_RevokesCoverageBeforeTheNextPageFinishes()
    {
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 2, Row(1), Row(2));
        await using var db = fixture.CreateNativeDbContext();
        var importer = Importer(client, new FinraDailyListRepository(db));
        await importer.Import();

        Page(client, 0, 2, Row(1, digest: "different"));
        using var cts = new CancellationTokenSource();
        client
            .GetOtcDailyListPage(Arg.Is(1), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async info =>
            {
                await using var observer = fixture.CreateNativeDbContext();
                var head = await new FinraDailyListRepository(observer).Read(Scope, default);
                head.State.Should().Be(FinraDailyListState.Disputed);
                head.VerifiedThrough.Should().BeNull();
                cts.Cancel();
                info.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return null;
            });

        await ((Func<Task>)(() => importer.Import(cts.Token)))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        (await db.Set<FinraDailyListSnapshot>().CountAsync()).Should().Be(1);
        Page(client, 0, 2, Row(1), Row(2));
        await importer.Import();
        var restored = await new FinraDailyListRepository(db).Read(Scope, default);
        restored.State.Should().Be(FinraDailyListState.Complete);
        restored.Generation.Should().Be(3);
        (await db.Set<FinraDailyListSnapshot>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ChangedOrDisappearedRecords_AreRetainedAndDisputed()
    {
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 2, Row(1), Row(2));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(client, repository);
        await importer.Import();
        var previous = await repository.Read(Scope, default);

        Page(client, 0, 1, Row(1, digest: "changed"));
        await importer.Import();

        var replacement = await repository.Read(Scope, default);
        replacement.State.Should().Be(FinraDailyListState.Disputed);
        replacement.Snapshot.SupersedesId.Should().Be(previous.SnapshotId);
        replacement
            .Snapshot.Entries.Single()
            .SupersedesEntryId.Should()
            .Be(previous.Snapshot.Entries.Single(entry => entry.OtcDailyListId == "1").Id);
        (await db.Set<FinraDailyListEntry>().CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task Resolver_CollectsBothAliasSidesAndMasterCandidatesWithoutInterpretingThem()
    {
        var client = Substitute.For<IFinraClient>();
        Page(
            client,
            0,
            3,
            Row(1, old: "TESTA", next: "TESTB"),
            Row(2, old: "TESTB", next: "TESTA", master: "example"),
            Row(3, old: "TESTC", master: "example")
        );
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        await Importer(client, repository).Import();

        var evidence = await new OtcDailyListResolver(repository, Clock).Resolve(
            ["TESTA", "testa"],
            AsOf
        );
        evidence["TESTA"]
            .Candidates.Select(entry => entry.OtcDailyListId)
            .Should()
            .Equal("1", "2", "3");
        evidence["TESTA"]
            .Candidates.Should()
            .OnlyContain(entry => entry.Disposition == FinraDailyListDisposition.Unresolved);
        evidence["testa"].Candidates.Should().BeEmpty();
    }

    [Fact]
    public async Task ConcurrentPromotion_OnlyOneFirstSnapshotCommits()
    {
        var client = Substitute.For<IFinraClient>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        client
            .GetOtcDailyListPage(Arg.Is(0), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (Interlocked.Increment(ref arrived) == 2)
                    ready.SetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                return new FinraDailyListPage(0, 1, "1", null, [Row(1)]);
            });

        await using var first = fixture.CreateNativeDbContext();
        await using var second = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(first);
        await Task.WhenAll(
            Importer(client, repository).Import(),
            Importer(client, new FinraDailyListRepository(second)).Import()
        );

        (await first.Set<FinraDailyListSnapshot>().CountAsync()).Should().Be(1);
        (await first.Set<FinraDailyListEntry>().CountAsync()).Should().Be(1);
        (await repository.Read(Scope, default)).Generation.Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentPromotion_LaterContraryObservationDisputesTheWinningCapture()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondClient = Substitute.For<IFinraClient>();
        secondClient
            .GetOtcDailyListPage(Arg.Is(0), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                waiting.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
                return new FinraDailyListPage(0, 1, "1", null, [Row(1, digest: "different")]);
            });
        await using var earlier = fixture.CreateNativeDbContext();
        await using var later = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(earlier);
        var pending = Importer(
                secondClient,
                new FinraDailyListRepository(later),
                clock: new FixedClock(Clock.GetUtcNow().AddSeconds(1))
            )
            .Import();

        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            var firstClient = Substitute.For<IFinraClient>();
            Page(firstClient, 0, 1, Row(1));
            await Importer(firstClient, repository).Import();
        }
        finally
        {
            release.SetResult();
            await pending;
        }

        var head = await repository.Read(Scope, default);
        head.State.Should().Be(FinraDailyListState.Disputed);
        head.VerifiedThrough.Should().BeNull();
        head.Generation.Should().Be(2);
        (await earlier.Set<FinraDailyListSnapshot>().CountAsync()).Should().Be(1);
    }

    private static FinraDailyListImportService Importer(
        IFinraClient client,
        FinraDailyListRepository repository,
        bool enabled = true,
        TimeProvider clock = null
    ) =>
        new(
            client,
            repository,
            Options.Create(new FinraScraperOptions { DailyListEnabled = enabled }),
            clock ?? Clock,
            NullLogger<FinraDailyListImportService>.Instance
        );

    private static void Page(
        IFinraClient client,
        int offset,
        int total,
        params FinraDailyListRecord[] rows
    )
    {
        client
            .GetOtcDailyListPage(Arg.Is(offset), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new FinraDailyListPage(offset, total, "1", null, rows));
    }

    private static FinraDailyListRecord Row(
        int id,
        string digest = null,
        string old = "TESTA",
        string next = null,
        string master = null
    ) =>
        new()
        {
            OtcDailyListId = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CalendarDay = AsOf,
            OldSymbol = old,
            NewSymbol = next,
            DividendMasterId = master,
            PayloadDigest = digest ?? $"test-{id}",
            PayloadJson = "{}",
        };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
