using Equibles.Finra.BusinessLogic;
using Equibles.Finra.BusinessLogic.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Contracts;
using Equibles.Finra.HostedService.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Finra;

[Collection(ParadeDbCollection.Name)]
public class OtcDailyListImportTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly From = new(2020, 1, 1);
    private static readonly DateOnly Through = new(2026, 3, 5);
    private static readonly FixedClock Clock = new(
        new DateTimeOffset(2026, 3, 7, 0, 15, 0, TimeSpan.Zero)
    );
    private const string Seed = "TESTA";
    private const string Other = "TESTZ";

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
    public async Task EmptyReconciledArchive_ReplaysWithoutInventingCoverage()
    {
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 0);
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(client, repository);

        await importer.Import();
        await importer.Import();

        var head = await repository.Read(FinraDailyListScope.Archive, default);
        head.Generation.Should().Be(1);
        head.State.Should().Be(FinraDailyListState.Unverified);
        head.Snapshot.FromDate.Should().BeNull();
        head.Snapshot.ThroughDate.Should().BeNull();
        head.VerifiedThrough.Should().BeNull();
        head.Snapshot.SourceTotal.Should().Be(0);
        (await db.Set<FinraDailyListSnapshot>().CountAsync()).Should().Be(1);
        (await Resolve(repository, Seed)).Coverage.Should().Be(OtcDailyListCoverage.Unverified);
    }

    [Fact]
    public async Task Archive_RevokesLegacyCoverageEvenWhenShutdownPreventsReplacement()
    {
        var scope = FinraDailyListScope.Archive;
        await using var db = fixture.CreateNativeDbContext();
        var legacy = new FinraDailyListSnapshot
        {
            ScopeHash = scope,
            ThroughDate = Through,
            State = FinraDailyListState.Complete,
            RetrievedAt = Clock.GetUtcNow(),
            Digest = "legacy",
            PageManifestJson = "{}",
        };
        db.Add(legacy);
        db.Add(
            new FinraDailyListHead
            {
                ScopeHash = scope,
                SnapshotId = legacy.Id,
                VerifiedThrough = Through,
                State = FinraDailyListState.Complete,
                Generation = 1,
                UpdatedAt = Clock.GetUtcNow(),
            }
        );
        await db.SaveChangesAsync();
        var client = Substitute.For<IFinraClient>();
        var repository = new FinraDailyListRepository(db);

        await ((Func<Task>)(() => Importer(client, repository).Import(new CancellationToken(true))))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        await client.DidNotReceiveWithAnyArgs().GetOtcDailyListPage(default, default, default);
        var head = await repository.Read(scope, default);
        head.VerifiedThrough.Should().BeNull();
        head.Generation.Should().Be(2);
        head.State.Should().Be(FinraDailyListState.Disputed);
        head.SnapshotId.Should().Be(legacy.Id);
    }

    [Theory]
    [InlineData(2, 4, "1", false, true)]
    [InlineData(2, 5, "1", false, false)]
    [InlineData(2, 4, "2", false, false)]
    [InlineData(3, 4, "1", false, false)]
    [InlineData(2, 4, "1", true, false)]
    public async Task Archive_ContinuesByReceivedCountAndRequiresConsistentPages(
        int returnedOffset,
        int returnedTotal,
        string schema,
        bool repeatKey,
        bool retained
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
        var repository = new FinraDailyListRepository(db);

        await Importer(client, repository).Import();

        await client.Received(1).GetOtcDailyListPage(2, 5000, Arg.Any<CancellationToken>());
        var head = await repository.Read(FinraDailyListScope.Archive, default);
        if (retained)
        {
            head.State.Should().Be(FinraDailyListState.Unverified);
            head.Snapshot.ReceivedTotal.Should().Be(4);
            head.Snapshot.PageManifestJson.Should().Contain("OTCDailyListID");
        }
        else
            head.Should().BeNull();
    }

    [Fact]
    public async Task Archive_PageBudgetRetainsOnlyTheObservedPrefix()
    {
        var client = Substitute.For<IFinraClient>();
        for (var i = 0; i < 4; i++)
            Page(client, i, 100, Row(i + 1));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);

        await Importer(client, repository).Import();

        await client.DidNotReceive().GetOtcDailyListPage(4, 5000, Arg.Any<CancellationToken>());
        var head = await repository.Read(FinraDailyListScope.Archive, default);
        head.State.Should().Be(FinraDailyListState.Unverified);
        head.Snapshot.SourceTotal.Should().Be(100);
        head.Snapshot.ReceivedTotal.Should().Be(4);
    }

    [Fact]
    public async Task ZeroProgress_DoesNotRetainAnInconsistentCapture()
    {
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 3, Row(1));
        Page(client, 1, 3);
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        await Importer(client, repository).Import();
        (await repository.Read(FinraDailyListScope.Archive, default)).Should().BeNull();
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
        var result = await repository.Read(FinraDailyListScope.Archive, default);
        using var manifest = System.Text.Json.JsonDocument.Parse(result.Snapshot.PageManifestJson);
        manifest
            .RootElement.GetProperty("Pages")[0]
            .GetProperty("Limit")
            .GetInt32()
            .Should()
            .Be(2500);
    }

    [Fact]
    public async Task Connected_RefetchesBothSidesUntilClosed()
    {
        var all = new[] { Row(1, old: "TESTB", next: Seed), Row(2, old: "TESTB", next: "TESTC") };
        var calls = new List<string[]>();
        var source = new TestSource(
            (aliases, _) =>
            {
                calls.Add(aliases.ToArray());
                return Task.FromResult(
                    Capture(
                        all.Where(row =>
                                aliases.Contains(row.OldSymbol) || aliases.Contains(row.NewSymbol)
                            )
                            .ToArray()
                    )
                );
            }
        );
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);

        await Importer(Substitute.For<IFinraClient>(), repository, source)
            .ImportConnected([Seed], From, Through);

        calls
            .Select(aliases => string.Join(",", aliases))
            .Should()
            .Equal("TESTA", "TESTA,TESTB", "TESTA,TESTB,TESTC");
        var result = await Resolve(repository, Seed);
        result.Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        result.VerifiedThrough.Should().Be(Through);
        result.Candidates.Select(row => row.OtcDailyListId).Should().Equal("1", "2");
        result
            .Candidates.Should()
            .OnlyContain(row => row.Disposition == FinraDailyListDisposition.Unresolved);
        var stale = await new OtcDailyListResolver(
            repository,
            new FixedClock(Clock.GetUtcNow().AddDays(4))
        ).Resolve([Seed], From, Through);
        stale[Seed].Coverage.Should().Be(OtcDailyListCoverage.Stale);
        stale[Seed].VerifiedThrough.Should().BeNull();
    }

    [Fact]
    public async Task Connected_EmptyAttestedResponseCoversOnlyItsStatedInterval()
    {
        var source = new TestSource((_, _) => Task.FromResult(Capture()));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        await Importer(Substitute.For<IFinraClient>(), repository, source)
            .ImportConnected([Seed], From, Through);

        var exact = await Resolve(repository, Seed);
        exact.Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        exact.Candidates.Should().BeEmpty();

        var earlier = (
            await new OtcDailyListResolver(repository, Clock).Resolve(
                [Seed],
                From.AddDays(-1),
                Through
            )
        )[Seed];
        earlier.Coverage.Should().Be(OtcDailyListCoverage.Stale);
        earlier.VerifiedThrough.Should().BeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Order_ArchiveFirstRequiresPositiveEvidenceOrReconciliation(
        bool changed,
        bool onNewSide
    )
    {
        const string alias = "TESTB";
        var positive = onNewSide ? Row(1, old: alias, next: Seed) : Row(1, next: alias);
        var replacement = onNewSide
            ? Row(1, digest: "changed", old: alias, next: Seed)
            : Row(1, digest: "changed", next: alias);
        var current = changed ? Capture(replacement) : Capture();
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 9, positive);
        for (var i = 1; i < 4; i++)
            Page(client, i, 9, Row(i + 1, old: "ELSE"));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var source = new TestSource(
            (aliases, _) => Task.FromResult(aliases.Contains(Other) ? Capture() : current)
        );
        var importer = new FinraDailyListImportService(
            client,
            repository,
            Options.Create(
                new FinraScraperOptions
                {
                    DailyListEnabled = true,
                    DailyListConnectedSymbols = [Seed, Other],
                }
            ),
            new FixedClock(new DateTimeOffset(2026, 3, 5, 23, 0, 0, TimeSpan.Zero)),
            NullLogger<FinraDailyListImportService>.Instance,
            source
        );

        await importer.Import();

        var archive = await repository.Read(FinraDailyListScope.Archive, default);
        archive.Snapshot.ReceivedTotal.Should().Be(4);
        archive.State.Should().Be(FinraDailyListState.Unverified);
        var first = await Resolve(repository, Seed);
        first.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        first
            .PendingReconciliations.Should()
            .ContainSingle()
            .Which.PayloadDigest.Should()
            .Be(positive.PayloadDigest);
        (await Resolve(repository, Other))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);

        await importer.ImportConnected([Seed], From, Through);
        (await Resolve(repository, Seed)).VerifiedThrough.Should().BeNull();

        current = changed
            ? current with
            {
                Reconciled = [new("1", positive.PayloadDigest)],
            }
            : Capture(positive);
        await importer.ImportConnected([Seed], From, Through);
        (await Resolve(repository, Seed))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);
        current = current with { Reconciled = [] };
        await importer.ImportConnected([Seed], From, Through);
        (await Resolve(repository, Seed))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);
    }

    [Fact]
    public async Task Order_ArchiveWitnessSurvivesAReplacementWithoutTheRow()
    {
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 1, Row(1));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(
            client,
            repository,
            new TestSource((_, _) => Task.FromResult(Capture()))
        );
        await importer.Import();
        Page(client, 0, 0);
        await importer.Import();

        await importer.ImportConnected([Seed], From, Through);

        (await Resolve(repository, Seed)).Coverage.Should().Be(OtcDailyListCoverage.Disputed);
    }

    [Fact]
    public async Task Order_ArchivePositivesOutsideTheConnectedScopeDoNotBlockCoverage()
    {
        var client = Substitute.For<IFinraClient>();
        Page(
            client,
            0,
            3,
            Row(1, calendarDay: From.AddDays(-1)),
            Row(2, old: Other),
            Row(3, calendarDay: Through.AddDays(1))
        );
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(
            client,
            repository,
            new TestSource((_, _) => Task.FromResult(Capture()))
        );
        await importer.Import();

        await importer.ImportConnected([Seed], From, Through);

        var result = await Resolve(repository, Seed);
        result.Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        result.PendingReconciliations.Should().BeEmpty();
    }

    [Fact]
    public async Task Order_CancelledFirstClosedResponseRetainsItsPositive()
    {
        using var cts = new CancellationTokenSource();
        var witness = Row(1);
        var first = true;
        var source = new TestSource(
            (_, _) =>
            {
                if (!first)
                    return Task.FromResult(Capture());

                first = false;
                cts.Cancel();
                return Task.FromResult(Capture(witness));
            }
        );
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(Substitute.For<IFinraClient>(), repository, source);
        await ((Func<Task>)(() => importer.ImportConnected([Seed], From, Through, cts.Token)))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        await importer.ImportConnected([Seed], From, Through);

        var result = await Resolve(repository, Seed);
        result.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        result
            .PendingReconciliations.Should()
            .ContainSingle()
            .Which.PayloadDigest.Should()
            .Be(witness.PayloadDigest);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task Order_FirstAliasDiscoveryCannotBeLostBeforeCertification(string outcome)
    {
        const string alias = "TESTB";
        var witness = Row(1, next: alias);
        var calls = new List<string[]>();
        using var cts = new CancellationTokenSource();
        var replacement =
            outcome == "changed" ? Capture(Row(1, digest: "changed", next: alias)) : Capture();
        var source = new TestSource(
            (aliases, _) =>
            {
                calls.Add(aliases.ToArray());
                if (calls.Count == 1)
                {
                    if (outcome == "cancelled")
                        cts.Cancel();
                    return Task.FromResult(Capture(witness));
                }

                return Task.FromResult(
                    outcome == "failed" && calls.Count == 2 ? null : replacement
                );
            }
        );
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(Substitute.For<IFinraClient>(), repository, source);
        if (outcome == "cancelled")
            await ((Func<Task>)(() => importer.ImportConnected([Seed], From, Through, cts.Token)))
                .Should()
                .ThrowAsync<OperationCanceledException>();
        else
            await importer.ImportConnected([Seed], From, Through);

        if (outcome is "failed" or "cancelled")
            await importer.ImportConnected([Seed], From, Through);

        var failed = await Resolve(repository, Seed);
        failed.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        failed
            .PendingReconciliations.Should()
            .ContainSingle()
            .Which.PayloadDigest.Should()
            .Be(witness.PayloadDigest);
        calls.Last().Should().Contain(alias);

        replacement =
            outcome == "changed"
                ? replacement with
                {
                    Reconciled = [new("1", witness.PayloadDigest)],
                }
                : Capture(witness);
        await importer.ImportConnected([Seed], From, Through);
        var recovered = await Resolve(repository, Seed);
        recovered.Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        recovered.PendingReconciliations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Archive_NewInRangeNoticeFencesConnectedCoverageBeforeCancellation(
        bool priorRows,
        bool onNewSide
    )
    {
        const string alias = "TESTB";
        var first = priorRows ? new[] { Row(1, next: alias) } : [];
        var match = priorRows ? alias : Seed;
        var added = onNewSide ? Row(2, old: "TESTC", next: match) : Row(2, old: match);
        var current = Capture(first);
        var source = new TestSource(
            (aliases, _) => Task.FromResult(aliases.Contains(Other) ? Capture() : current)
        );
        var client = Substitute.For<IFinraClient>();
        using var cts = new CancellationTokenSource();
        client
            .GetOtcDailyListPage(0, 5000, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return new FinraDailyListPage(0, 1, "1", null, [added]);
            });
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(client, repository, source);
        await importer.ImportConnected([Seed, Other], From, Through);
        var scope = FinraDailyListScope.Connected(Seed);
        var before = await repository.Read(scope, default);
        before.State.Should().Be(FinraDailyListState.Complete);

        await ((Func<Task>)(() => importer.Import(cts.Token)))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        var after = await repository.Read(scope, default);
        after.State.Should().Be(FinraDailyListState.Disputed);
        after.VerifiedThrough.Should().BeNull();
        after.SnapshotId.Should().Be(before.SnapshotId);
        after.Generation.Should().BeGreaterThan(before.Generation);
        (await Resolve(repository, Other))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);
        var evidence = await Resolve(repository, Seed);
        evidence
            .PendingReconciliations.Should()
            .ContainSingle()
            .Which.SourceId.Should()
            .Be(added.OtcDailyListId);

        await importer.ImportConnected([Seed], From, Through);
        (await Resolve(repository, Seed)).Coverage.Should().Be(OtcDailyListCoverage.Disputed);

        current = Capture([.. first, added]);
        await importer.ImportConnected([Seed], From, Through);
        var recovered = await Resolve(repository, Seed);
        recovered.Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        recovered.PendingReconciliations.Should().BeEmpty();
    }

    [Fact]
    public async Task Connected_NewNoticeFencesAnotherScopeWithoutPoisoningTheCoherentRefresh()
    {
        const string alias = "TESTB";
        var link = Row(1, next: alias);
        var current = Capture(link);
        var source = new TestSource((_, _) => Task.FromResult(current));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(Substitute.For<IFinraClient>(), repository, source);
        await importer.ImportConnected([Seed, alias], From, Through);

        current = Capture(link, Row(2, old: alias));
        await importer.ImportConnected([alias], From, Through);

        var displaced = await Resolve(repository, Seed);
        displaced.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        displaced.PendingReconciliations.Should().ContainSingle().Which.SourceId.Should().Be("2");
        var refreshed = await Resolve(repository, alias);
        refreshed.Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        refreshed.PendingReconciliations.Should().BeEmpty();
    }

    [Fact]
    public async Task Connected_DisappearanceInsideOverlappingAttestationsRequiresReconciliation()
    {
        var current = Capture(Row(1)) with { From = From.AddDays(-5) };
        var source = new TestSource((_, _) => Task.FromResult(current));
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 0);
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(client, repository, source);
        await importer.ImportConnected([Seed], From, Through);

        await importer.Import();
        (await Resolve(repository, Seed))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);

        current = Capture();
        await importer.ImportConnected([Seed], From, Through);
        var missing = await Resolve(repository, Seed);
        missing.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        missing
            .PendingReconciliations.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new FinraDailyListObservation("1", "test-1"));

        current = current with { Reconciled = [new("1", "test-1")] };
        await importer.ImportConnected([Seed], From, Through);
        (await Resolve(repository, Seed))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);
    }

    [Fact]
    public async Task Connected_FailedAliasRefetchKeepsTheNewNoticePending()
    {
        const string addedAlias = "TESTB";
        var discovering = false;
        var source = new TestSource(
            (aliases, _) =>
                Task.FromResult(
                    !discovering ? Capture()
                    : aliases.Contains(addedAlias) ? null
                    : Capture(Row(1, next: addedAlias))
                )
        );
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(Substitute.For<IFinraClient>(), repository, source);
        await importer.ImportConnected([Seed], From, Through);

        discovering = true;
        await importer.ImportConnected([Seed], From, Through);
        var failed = await Resolve(repository, Seed);
        failed.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        failed
            .PendingReconciliations.Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                new FinraDailyListObservation(
                    "1",
                    "test-1",
                    MissingFromCapture: true,
                    Witness: new("1", "test-1", Through, Seed, addedAlias)
                )
            );

        discovering = false;
        await importer.ImportConnected([Seed], From, Through);
        (await Resolve(repository, Seed)).VerifiedThrough.Should().BeNull();
    }

    [Fact]
    public async Task Archive_NoticeOutsideAttestedDatesLeavesCoverageIntact()
    {
        var source = new TestSource((_, _) => Task.FromResult(Capture()));
        var client = Substitute.For<IFinraClient>();
        Page(client, 0, 1, Row(1, calendarDay: Through.AddDays(1)));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(client, repository, source);
        await importer.ImportConnected([Seed], From, Through);

        await importer.Import();

        var coverage = await Resolve(repository, Seed);
        coverage.Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        coverage.PendingReconciliations.Should().BeEmpty();
    }

    [Fact]
    public async Task Connected_DisappearanceOutsideOverlapLeavesNarrowerCoverageIntact()
    {
        var firstDay = From.AddDays(-1);
        var current = Capture(Row(1, calendarDay: firstDay)) with { From = firstDay };
        var source = new TestSource((_, _) => Task.FromResult(current));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(Substitute.For<IFinraClient>(), repository, source);
        await importer.ImportConnected([Seed], From, Through);

        current = Capture();
        await importer.ImportConnected([Seed], From, Through);

        var coverage = await Resolve(repository, Seed);
        coverage.Coverage.Should().Be(OtcDailyListCoverage.CompleteCapture);
        coverage.PendingReconciliations.Should().BeEmpty();
        coverage.Candidates.Should().BeEmpty();
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("unattested")]
    [InlineData("short-bounds")]
    [InlineData("unrelated")]
    [InlineData("open-chain")]
    public async Task Connected_OneWithheldSetLeavesAnotherSetProvable(string problem)
    {
        var counter = 0;
        var source = new TestSource(
            (aliases, _) =>
                Task.FromResult(
                    aliases.Contains(Other)
                        ? Capture(Row(50, old: Other))
                        : problem switch
                        {
                            "oversized" => Capture(Row(1)) with
                            {
                                Page = new(0, 9000, "1", null, [Row(1)]),
                            },
                            "unattested" => null,
                            "short-bounds" => Capture(Row(1)) with { From = From.AddDays(1) },
                            "unrelated" => Capture(Row(1, old: "BAD")),
                            _ => Capture(Row(1, old: Seed, next: $"CHAIN{++counter}")),
                        }
                )
        );
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);

        await Importer(Substitute.For<IFinraClient>(), repository, source)
            .ImportConnected([Seed, Other], From, Through);

        (await Resolve(repository, Seed)).VerifiedThrough.Should().BeNull();
        (await Resolve(repository, Other))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);
    }

    [Fact]
    public async Task Connected_UnsupportedSourceWithholdsInsteadOfUsingSeparateRequests()
    {
        var client = Substitute.For<IFinraClient>();
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        await Importer(client, repository).ImportConnected([Seed], From, Through);
        await client.DidNotReceiveWithAnyArgs().GetOtcDailyListPage(default, default, default);
        (await Resolve(repository, Seed)).VerifiedThrough.Should().BeNull();
    }

    [Fact]
    public async Task Connected_DisputesSurviveReplayUntilExplicitlyReconciled()
    {
        var current = Capture(Row(1), Row(2));
        var source = new TestSource(
            (aliases, _) =>
                Task.FromResult(aliases.Contains(Other) ? Capture(Row(50, old: Other)) : current)
        );
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(Substitute.For<IFinraClient>(), repository, source);
        await importer.ImportConnected([Seed, Other], From, Through);

        current = Capture(Row(1, digest: "changed"));
        await importer.ImportConnected([Seed], From, Through);
        var disputed = await Resolve(repository, Seed);
        disputed.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        disputed
            .PendingReconciliations.Should()
            .BeEquivalentTo(
                new[]
                {
                    new FinraDailyListObservation("1", "test-1"),
                    new FinraDailyListObservation("2", "test-2"),
                }
            );
        await importer.ImportConnected([Seed], From, Through);
        var repeated = await Resolve(repository, Seed);
        repeated.Generation.Should().Be(disputed.Generation);
        repeated.VerifiedThrough.Should().BeNull();
        repeated.PendingReconciliations.Should().Equal(disputed.PendingReconciliations);
        (await Resolve(repository, Other))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);

        current = current with { Reconciled = [new("1", "test-1")] };
        await importer.ImportConnected([Seed], From, Through);
        (await Resolve(repository, Seed))
            .PendingReconciliations.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new FinraDailyListObservation("2", "test-2"));
        current = current with
        {
            Reconciled = [new("1", "test-1"), new FinraDailyListObservation("2", "test-2")],
        };
        await importer.ImportConnected([Seed], From, Through);
        (await Resolve(repository, Seed))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);
        (await db.Set<FinraDailyListEntry>().CountAsync(row => row.OtcDailyListId == "2"))
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task Archive_ContraryObservationFencesCompetingHeadsEvenAtShutdown()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var client = Substitute.For<IFinraClient>();
        client
            .GetOtcDailyListPage(0, 5000, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                started.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
                cts.Cancel();
                return new FinraDailyListPage(0, 1, "1", null, [Row(1, digest: "contrary")]);
            });
        var current = Capture(Row(1));
        var source = new TestSource((_, _) => Task.FromResult(current));
        await using var first = fixture.CreateNativeDbContext();
        await using var second = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(second);
        var connected = Importer(Substitute.For<IFinraClient>(), repository, source);
        var archive = Importer(client, new FinraDailyListRepository(first)).Import(cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            await connected.ImportConnected([Seed], From, Through);
            current = Capture(Row(1), Row(2));
            await connected.ImportConnected([Seed], From, Through);
        }
        finally
        {
            release.SetResult();
        }

        await ((Func<Task>)(() => archive)).Should().ThrowAsync<OperationCanceledException>();
        var after = await Resolve(repository, Seed);
        after.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        after.PendingReconciliations.Should().Contain(new FinraDailyListObservation("1", "test-1"));
    }

    [Fact]
    public async Task Connected_StaleCaptureCannotReplaceTheCompetingGeneration()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TestSource(
            async (_, _) =>
            {
                started.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
                return Capture(Row(1), Row(2));
            }
        );
        var current = new TestSource((_, _) => Task.FromResult(Capture(Row(1))));
        var client = Substitute.For<IFinraClient>();
        await using var earlier = fixture.CreateNativeDbContext();
        await using var later = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(later);
        var pending = Importer(client, new FinraDailyListRepository(earlier), stale)
            .ImportConnected([Seed], From, Through);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            await Importer(client, repository, current).ImportConnected([Seed], From, Through);
        }
        finally
        {
            release.SetResult();
            await pending;
        }

        var result = await Resolve(repository, Seed);
        result.Generation.Should().Be(1);
        result.Candidates.Should().ContainSingle().Which.OtcDailyListId.Should().Be("1");
    }

    [Fact]
    public async Task Connected_ReconciliationFencesOtherScopesUsingTheDisplacedVersion()
    {
        var capture = Capture(Row(1, next: Other));
        var source = new TestSource((_, _) => Task.FromResult(capture));
        await using var db = fixture.CreateNativeDbContext();
        var repository = new FinraDailyListRepository(db);
        var importer = Importer(Substitute.For<IFinraClient>(), repository, source);
        await importer.ImportConnected([Seed, Other], From, Through);

        capture = Capture(Row(1, digest: "corrected", next: Other)) with
        {
            Reconciled = [new("1", "test-1")],
        };
        await importer.ImportConnected([Seed], From, Through);

        (await Resolve(repository, Seed))
            .Coverage.Should()
            .Be(OtcDailyListCoverage.CompleteCapture);
        var displaced = await Resolve(repository, Other);
        displaced.Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        displaced
            .PendingReconciliations.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new FinraDailyListObservation("1", "test-1"));
    }

    [Fact]
    public async Task Publication_TwoInitialObservationsCannotPublishContradictoryScopes()
    {
        await using var earlier = fixture.CreateNativeDbContext();
        await using var later = fixture.CreateNativeDbContext();
        var first = new FinraDailyListRepository(earlier);
        var second = new FinraDailyListRepository(later);
        var scopeA = FinraDailyListScope.Connected(Seed);
        var scopeB = FinraDailyListScope.Connected(Other);
        var none = new HashSet<FinraDailyListObservation>();
        var observationsA = new Dictionary<string, FinraDailyListObservedRow>(
            StringComparer.Ordinal
        )
        {
            ["1"] = new("1", "A", Through, Seed, Other),
        };
        var observationsB = new Dictionary<string, FinraDailyListObservedRow>(
            StringComparer.Ordinal
        )
        {
            ["1"] = new("1", "B", Through, Seed, Other),
        };
        var positionA = await first.Observe(
            scopeA,
            (0, 0),
            observationsA,
            [Seed, Other],
            From,
            Through,
            none,
            Clock.GetUtcNow()
        );
        var positionB = await second.Observe(
            scopeB,
            (0, 0),
            observationsB,
            [Seed, Other],
            From,
            Through,
            none,
            Clock.GetUtcNow()
        );

        (await first.TryPublish(positionA.Value, Snapshot(scopeA, "A"), none, default))
            .Should()
            .BeTrue();
        (await second.TryPublish(positionB.Value, Snapshot(scopeB, "B"), none, default))
            .Should()
            .BeFalse();
        await second.Observe(
            scopeB,
            null,
            observationsB,
            [Seed, Other],
            From,
            Through,
            none,
            Clock.GetUtcNow()
        );

        (await Resolve(first, Seed)).Coverage.Should().Be(OtcDailyListCoverage.Disputed);
        (await Resolve(second, Other)).VerifiedThrough.Should().BeNull();

        static FinraDailyListSnapshot Snapshot(string scope, string digest) =>
            new()
            {
                ScopeHash = scope,
                RetrievedAt = Clock.GetUtcNow(),
                Digest = digest,
                FromDate = From,
                ThroughDate = Through,
                SourceTotal = 1,
                ReceivedTotal = 1,
                State = FinraDailyListState.Complete,
                PageManifestJson = "{}",
                Entries =
                [
                    new()
                    {
                        OtcDailyListId = "1",
                        OldSymbol = Seed,
                        NewSymbol = Other,
                        CalendarDay = Through,
                        PayloadDigest = digest,
                        PayloadJson = "{}",
                        Disposition = FinraDailyListDisposition.Unresolved,
                    },
                ],
            };
    }

    [Fact]
    public async Task Publication_CancellationAfterInsertRollsBackSnapshotAndHead()
    {
        using var cts = new CancellationTokenSource();
        await using var db = fixture.CreateDbContext(options =>
            options.AddInterceptors(new CancelAfterSave(cts))
        );
        var repository = new FinraDailyListRepository(db);
        var scope = FinraDailyListScope.Connected(Seed);
        var snapshot = new FinraDailyListSnapshot
        {
            ScopeHash = scope,
            RetrievedAt = Clock.GetUtcNow(),
            Digest = "test",
            State = FinraDailyListState.Unverified,
            PageManifestJson = "{}",
        };

        await (
            (Func<Task>)(
                () =>
                    repository.TryPublish(
                        (0, 0),
                        snapshot,
                        new HashSet<FinraDailyListObservation>(),
                        cts.Token
                    )
            )
        )
            .Should()
            .ThrowAsync<OperationCanceledException>();
        await using var observer = fixture.CreateNativeDbContext();
        (await new FinraDailyListRepository(observer).Read(scope, default)).Should().BeNull();
        (await observer.Set<FinraDailyListSnapshot>().CountAsync()).Should().Be(0);
    }

    private static async Task<OtcDailyListEvidence> Resolve(
        FinraDailyListRepository repository,
        string symbol
    ) =>
        (await new OtcDailyListResolver(repository, Clock).Resolve([symbol], From, Through))[
            symbol
        ];

    private static FinraDailyListImportService Importer(
        IFinraClient client,
        FinraDailyListRepository repository,
        IFinraDailyListConnectedSource source = null,
        bool enabled = true
    ) =>
        new(
            client,
            repository,
            Options.Create(new FinraScraperOptions { DailyListEnabled = enabled }),
            Clock,
            NullLogger<FinraDailyListImportService>.Instance,
            source
        );

    private static void Page(
        IFinraClient client,
        int offset,
        int total,
        params FinraDailyListRecord[] rows
    ) =>
        client
            .GetOtcDailyListPage(Arg.Is(offset), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new FinraDailyListPage(offset, total, "1", null, rows));

    private static FinraDailyListConnectedCapture Capture(params FinraDailyListRecord[] rows) =>
        new(new(0, rows.Length, "1", null, rows), From, Through, "synthetic", []);

    private static FinraDailyListRecord Row(
        int id,
        string digest = null,
        string old = Seed,
        string next = null,
        DateOnly? calendarDay = null
    ) =>
        new()
        {
            OtcDailyListId = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CalendarDay = calendarDay ?? Through,
            OldSymbol = old,
            NewSymbol = next,
            PayloadDigest = digest ?? $"test-{id}",
            PayloadJson = "{}",
        };

    private sealed class TestSource(
        Func<IReadOnlyList<string>, CancellationToken, Task<FinraDailyListConnectedCapture>> read
    ) : IFinraDailyListConnectedSource
    {
        public Task<FinraDailyListConnectedCapture> Read(
            IReadOnlyList<string> aliases,
            DateOnly requiredFrom,
            DateOnly requiredThrough,
            int limit,
            CancellationToken cancellationToken
        ) => read(aliases, cancellationToken);
    }

    private sealed class CancelAfterSave(CancellationTokenSource cts) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData data,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            cts.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
