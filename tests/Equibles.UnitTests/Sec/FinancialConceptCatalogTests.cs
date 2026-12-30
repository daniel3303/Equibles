using System.Collections.Concurrent;
using System.Transactions;
using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.FinancialFacts.Repositories.Extensions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public sealed class FinancialConceptCatalogTests : IDisposable
{
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();
    }

    [Fact]
    public async Task Resolve_SecondCallOnStandardTaxonomiesWithAbsentPairs_IssuesZeroDatabaseQueries()
    {
        var db = CreateDb();
        var revenues = Key(FactTaxonomy.UsGaap, "Revenues");
        var ifrsRevenue = Key(FactTaxonomy.IfrsFull, "Revenue");
        var deiShares = Key(FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding");

        var loadCount = 0;
        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    Interlocked.Increment(ref loadCount);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([
                        revenues,
                        ifrsRevenue,
                        deiShares,
                    ]);
                },
                new FakeTimeProvider()
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        var first = await repo.Resolve(
            [FactTaxonomy.UsGaap, FactTaxonomy.IfrsFull, FactTaxonomy.Dei],
            ["Revenues", "Revenue", "AbsentTag"]
        );
        var second = await repo.Resolve(
            [FactTaxonomy.UsGaap, FactTaxonomy.IfrsFull, FactTaxonomy.Srt, FactTaxonomy.Invest],
            ["Revenues", "CompletelyAbsent", "AnotherMissing"]
        );

        first.Should().BeEquivalentTo([revenues, ifrsRevenue]);
        second.Should().BeEquivalentTo([revenues]);
        loadCount.Should().Be(1);
        repo.DbReadCount.Should().Be(0);
    }

    [Fact]
    public async Task Resolve_AfterAdvancingClockPastSixtySeconds_BecomesAwareOfNewlyInsertedConcept()
    {
        var db = CreateDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var revenues = Key(FactTaxonomy.UsGaap, "Revenues");
        var netIncome = Key(FactTaxonomy.UsGaap, "NetIncomeLoss");
        var backing = new List<ConceptKey> { revenues };
        var loadCount = 0;

        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    Interlocked.Increment(ref loadCount);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([.. backing]);
                },
                clock
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        (await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues", "NetIncomeLoss"]))
            .Should()
            .BeEquivalentTo([revenues]);

        backing.Add(netIncome);
        clock.Advance(TimeSpan.FromSeconds(59));

        (await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues", "NetIncomeLoss"]))
            .Should()
            .BeEquivalentTo([revenues]);
        loadCount.Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(2));

        // First call after TTL serves the prior snapshot immediately and kicks off the refresh.
        var staleRead = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues", "NetIncomeLoss"]);
        staleRead.Should().BeEquivalentTo([revenues]);
        await catalog.WaitForInFlightRefreshAsync();

        var freshRead = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues", "NetIncomeLoss"]);
        freshRead.Should().BeEquivalentTo([revenues, netIncome]);
        loadCount.Should().Be(2);
        repo.DbReadCount.Should().Be(0);
    }

    [Fact]
    public async Task Resolve_ConcurrentCallersDuringStaleRefresh_ServePreviousSnapshotWithoutStampede()
    {
        var db = CreateDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var v1 = Key(FactTaxonomy.UsGaap, "Revenues");
        var v2 = Key(FactTaxonomy.UsGaap, "NetIncomeLoss");
        var refreshGate = new TaskCompletionSource<IReadOnlyList<ConceptKey>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var refreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var loadCount = 0;

        var catalog = Track(
            new FinancialConceptCatalog(
                async _ =>
                {
                    var call = Interlocked.Increment(ref loadCount);
                    if (call == 1)
                        return [v1];

                    refreshStarted.TrySetResult();
                    return await refreshGate.Task;
                },
                clock
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        (await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues", "NetIncomeLoss"]))
            .Should()
            .BeEquivalentTo([v1]);

        clock.Advance(TimeSpan.FromSeconds(61));

        var concurrentTasks = Enumerable
            .Range(0, 10)
            .Select(_ => repo.Resolve([FactTaxonomy.UsGaap], ["Revenues", "NetIncomeLoss"]))
            .ToArray();
        var results = await Task.WhenAll(concurrentTasks);

        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        results.Should().AllSatisfy(keys => keys.Should().BeEquivalentTo([v1]));
        loadCount.Should().Be(2);

        refreshGate.SetResult([v1, v2]);
        await catalog.WaitForInFlightRefreshAsync();

        (await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues", "NetIncomeLoss"]))
            .Should()
            .BeEquivalentTo([v1, v2]);
        loadCount.Should().Be(2);
        repo.DbReadCount.Should().Be(0);
    }

    [Fact]
    public async Task GetSnapshotAsync_BackgroundRefreshFails_KeepsPriorSnapshotAndRetriesAfterBackoff()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var v1 = Key(FactTaxonomy.UsGaap, "Revenues");
        var v2 = Key(FactTaxonomy.UsGaap, "Assets");
        var attempts = 0;

        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    var attempt = Interlocked.Increment(ref attempts);
                    return attempt switch
                    {
                        1 => Task.FromResult<IReadOnlyList<ConceptKey>>([v1]),
                        2 => Task.FromException<IReadOnlyList<ConceptKey>>(
                            new InvalidOperationException("transient failure")
                        ),
                        _ => Task.FromResult<IReadOnlyList<ConceptKey>>([v1, v2]),
                    };
                },
                clock
            )
        );

        var initial = await catalog.GetSnapshotAsync();
        initial.Keys.Should().BeEquivalentTo([(FactTaxonomy.UsGaap, "Revenues")]);

        clock.Advance(TimeSpan.FromSeconds(61));
        var duringFailure = await catalog.GetSnapshotAsync();
        duringFailure.Keys.Should().BeEquivalentTo([(FactTaxonomy.UsGaap, "Revenues")]);
        await catalog.WaitForInFlightRefreshAsync();

        // Still inside the failure backoff window: no immediate retry storm.
        clock.Advance(TimeSpan.FromSeconds(2));
        var duringBackoff = await catalog.GetSnapshotAsync();
        duringBackoff.Keys.Should().BeEquivalentTo([(FactTaxonomy.UsGaap, "Revenues")]);
        attempts.Should().Be(2);

        // Once the backoff window elapses, the next call triggers a clean retry.
        clock.Advance(TimeSpan.FromSeconds(5));
        _ = await catalog.GetSnapshotAsync();
        await catalog.WaitForInFlightRefreshAsync();

        var recovered = await catalog.GetSnapshotAsync();
        recovered
            .Keys.Should()
            .BeEquivalentTo([(FactTaxonomy.UsGaap, "Revenues"), (FactTaxonomy.UsGaap, "Assets")]);
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task Resolve_FailedInitialLoad_FallsThroughToDatabaseAndRetriesOnNextCall()
    {
        var db = CreateDb();
        var dbConcept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        db.Add(dbConcept);
        await db.SaveChangesAsync();

        var attempts = 0;
        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    var attempt = Interlocked.Increment(ref attempts);
                    if (attempt == 1)
                        return Task.FromException<IReadOnlyList<ConceptKey>>(
                            new InvalidOperationException("cold load failed")
                        );
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([
                        new ConceptKey(dbConcept.Id, dbConcept.Taxonomy, dbConcept.Tag),
                    ]);
                },
                new FakeTimeProvider()
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        var first = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
        first.Should().ContainSingle(k => k.Id == dbConcept.Id);
        attempts.Should().Be(1);
        repo.DbReadCount.Should().Be(1);

        // Failure was not cached: second call retries catalog load and avoids DB fallback.
        var second = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
        second.Should().ContainSingle(k => k.Id == dbConcept.Id);
        attempts.Should().Be(2);
        repo.DbReadCount.Should().Be(1);

        // Third call serves directly from the warm snapshot.
        var third = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
        third.Should().ContainSingle(k => k.Id == dbConcept.Id);
        attempts.Should().Be(2);
        repo.DbReadCount.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_ActiveEfTransaction_BypassesCatalogAndIsolatesRollback()
    {
        var db = CreateDb(withTrackingTransactions: true);
        var committed = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        db.Add(committed);
        await db.SaveChangesAsync();

        var loadCount = 0;
        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    Interlocked.Increment(ref loadCount);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([
                        new ConceptKey(committed.Id, committed.Taxonomy, committed.Tag),
                    ]);
                },
                new FakeTimeProvider()
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        // Inside a transaction while catalog is cold: bypass both reading AND warming.
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var uncommitted = new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = "UncommittedTag",
            };
            db.Add(uncommitted);
            await db.SaveChangesAsync();

            var insideTx = await repo.Resolve(
                [FactTaxonomy.UsGaap],
                ["Revenues", "UncommittedTag"]
            );

            insideTx.Select(k => k.Tag).Should().BeEquivalentTo(["Revenues", "UncommittedTag"]);
            loadCount.Should().Be(0);
            repo.DbReadCount.Should().Be(1);

            // Simulate rollback removing the uncommitted row before leaving the transaction.
            db.Remove(uncommitted);
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }

        // After transaction ends, normal reads warm and use the catalog.
        var afterTx = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues", "UncommittedTag"]);
        afterTx.Select(k => k.Tag).Should().BeEquivalentTo(["Revenues"]);
        loadCount.Should().Be(1);
        repo.DbReadCount.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_AmbientTransactionScope_BypassesCatalogCompletely()
    {
        var db = CreateDb();
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        db.Add(concept);
        await db.SaveChangesAsync();

        var loadCount = 0;
        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    Interlocked.Increment(ref loadCount);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([
                        new ConceptKey(concept.Id, concept.Taxonomy, concept.Tag),
                    ]);
                },
                new FakeTimeProvider()
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var insideScope = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
            insideScope.Should().ContainSingle(k => k.Id == concept.Id);
            loadCount.Should().Be(0);
            repo.DbReadCount.Should().Be(1);
        }

        var outsideScope = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
        outsideScope.Should().ContainSingle(k => k.Id == concept.Id);
        loadCount.Should().Be(1);
        repo.DbReadCount.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_MixedStandardAndCustom_QueriesDatabaseOnlyForCustom()
    {
        var db = CreateDb();
        var standardInCatalog = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
        };
        var standardOnlyInDb = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "OnlyInDbNotSnapshot",
        };
        var customInDb = new FinancialConcept { Taxonomy = FactTaxonomy.Custom, Tag = "acme:ARR" };
        db.AddRange(standardInCatalog, standardOnlyInDb, customInDb);
        await db.SaveChangesAsync();

        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                    Task.FromResult<IReadOnlyList<ConceptKey>>([
                        new ConceptKey(
                            standardInCatalog.Id,
                            standardInCatalog.Taxonomy,
                            standardInCatalog.Tag
                        ),
                    ]),
                new FakeTimeProvider()
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        var result = await repo.Resolve(
            [FactTaxonomy.UsGaap, FactTaxonomy.Custom],
            ["Revenues", "OnlyInDbNotSnapshot", "acme:ARR"]
        );

        // OnlyInDbNotSnapshot is present in DB under UsGaap; its absence proves the DB query
        // was restricted strictly to FactTaxonomy.Custom.
        result
            .Select(k => (k.Taxonomy, k.Tag))
            .Should()
            .BeEquivalentTo([(FactTaxonomy.UsGaap, "Revenues"), (FactTaxonomy.Custom, "acme:ARR")]);
        repo.DbReadCount.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_CustomOnly_DoesNotWarmCatalogAndQueriesDatabaseDirectly()
    {
        var db = CreateDb();
        var custom = new FinancialConcept { Taxonomy = FactTaxonomy.Custom, Tag = "acme:ARR" };
        db.Add(custom);
        await db.SaveChangesAsync();

        var loadCount = 0;
        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    Interlocked.Increment(ref loadCount);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([]);
                },
                new FakeTimeProvider()
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        var result = await repo.Resolve([FactTaxonomy.Custom], ["acme:ARR"]);

        result.Should().ContainSingle(k => k.Id == custom.Id);
        loadCount.Should().Be(0);
        repo.DbReadCount.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_DuplicateTaxonomiesAndTags_ReturnsDeduplicatedKeys()
    {
        var db = CreateDb();
        var revenues = Key(FactTaxonomy.UsGaap, "Revenues");
        var ifrsRevenue = Key(FactTaxonomy.IfrsFull, "Revenue");
        var catalog = Track(
            new FinancialConceptCatalog(
                _ => Task.FromResult<IReadOnlyList<ConceptKey>>([revenues, ifrsRevenue]),
                new FakeTimeProvider()
            )
        );
        var repo = new CountingFinancialConceptRepository(db, catalog, allowNonNpgsqlCatalog: true);

        var result = await repo.Resolve(
            [
                FactTaxonomy.UsGaap,
                FactTaxonomy.UsGaap,
                FactTaxonomy.IfrsFull,
                FactTaxonomy.IfrsFull,
            ],
            ["Revenues", "Revenues", "Revenue", "Revenue"]
        );

        result.Should().HaveCount(2);
        result.Should().BeEquivalentTo([revenues, ifrsRevenue]);
    }

    [Fact]
    public async Task ReadTogether_WorksWithCatalogEnabledAndDisabled()
    {
        var db = CreateDb();
        var revenues = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        var equity = new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Equity" };
        db.AddRange(revenues, equity);
        await db.SaveChangesAsync();

        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                    Task.FromResult<IReadOnlyList<ConceptKey>>([
                        new ConceptKey(revenues.Id, revenues.Taxonomy, revenues.Tag),
                        new ConceptKey(equity.Id, equity.Taxonomy, equity.Tag),
                    ]),
                new FakeTimeProvider()
            )
        );

        var askedWithCatalog =
            new ConcurrentDictionary<(FactTaxonomy Taxonomy, string Tag), byte>();
        var withCatalog = new CountingFinancialConceptRepository(
            db,
            catalog,
            allowNonNpgsqlCatalog: true
        );
        using (withCatalog.ReadTogether(askedWithCatalog))
        {
            var r1 = await withCatalog.Resolve([FactTaxonomy.UsGaap], ["Revenues", "Missing"]);
            var r2 = await withCatalog.Resolve([FactTaxonomy.IfrsFull], ["Equity"]);

            r1.Should().ContainSingle(k => k.Id == revenues.Id);
            r2.Should().ContainSingle(k => k.Id == equity.Id);
        }
        withCatalog.DbReadCount.Should().Be(0);

        var askedWithoutCatalog =
            new ConcurrentDictionary<(FactTaxonomy Taxonomy, string Tag), byte>();
        var withoutCatalogFirst = new CountingFinancialConceptRepository(db);
        using (withoutCatalogFirst.ReadTogether(askedWithoutCatalog))
        {
            await withoutCatalogFirst.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
            await withoutCatalogFirst.Resolve([FactTaxonomy.IfrsFull], ["Equity"]);
        }

        var withoutCatalogSecond = new CountingFinancialConceptRepository(db);
        using (withoutCatalogSecond.ReadTogether(askedWithoutCatalog))
        {
            var r1 = await withoutCatalogSecond.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
            var r2 = await withoutCatalogSecond.Resolve([FactTaxonomy.IfrsFull], ["Equity"]);

            r1.Should().ContainSingle(k => k.Id == revenues.Id);
            r2.Should().ContainSingle(k => k.Id == equity.Id);
        }
        withoutCatalogSecond.DbReadCount.Should().Be(1);
    }

    [Fact]
    public async Task GetSnapshotAsync_SuppressesExecutionContextFlowAndIsolatesCancellationToken()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var ambient = new AsyncLocal<string>();
        var observedAmbient = new ConcurrentQueue<string>();
        var observedTokens = new ConcurrentQueue<CancellationToken>();
        var coldGate = new TaskCompletionSource<IReadOnlyList<ConceptKey>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var coldStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = 0;

        var catalog = Track(
            new FinancialConceptCatalog(
                async ct =>
                {
                    observedAmbient.Enqueue(ambient.Value);
                    observedTokens.Enqueue(ct);
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        coldStarted.TrySetResult();
                        return await coldGate.Task;
                    }
                    return [Key(FactTaxonomy.UsGaap, "Revenues")];
                },
                clock
            )
        );

        ambient.Value = "caller-interceptor-state";
        using var callerCts = new CancellationTokenSource();

        var coldCaller = catalog.GetSnapshotAsync(callerCts.Token).AsTask();
        await coldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        callerCts.Cancel();

        await FluentActions
            .Awaiting(() => coldCaller)
            .Should()
            .ThrowAsync<OperationCanceledException>();

        observedTokens.TryDequeue(out var coldLoaderToken).Should().BeTrue();
        coldLoaderToken.Should().NotBe(callerCts.Token);
        coldLoaderToken.IsCancellationRequested.Should().BeFalse();

        coldGate.SetResult([Key(FactTaxonomy.UsGaap, "Revenues")]);
        await catalog.WaitForInFlightRefreshAsync();

        // Trigger a stale background refresh while ambient AsyncLocal is set.
        clock.Advance(TimeSpan.FromSeconds(61));
        _ = await catalog.GetSnapshotAsync();
        await catalog.WaitForInFlightRefreshAsync();

        observedAmbient.Should().HaveCount(2);
        observedAmbient.Should().OnlyContain(v => v == null);
    }

    [Fact]
    public async Task Invalidate_AndSeparateInstances_IsolateStateAndForceReload()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var alphaV1 = Key(FactTaxonomy.UsGaap, "AlphaV1");
        var alphaV2 = Key(FactTaxonomy.UsGaap, "AlphaV2");
        var beta = Key(FactTaxonomy.IfrsFull, "Beta");

        var alphaCalls = 0;
        var catalogA = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    var call = Interlocked.Increment(ref alphaCalls);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>(
                        call == 1 ? [alphaV1] : [alphaV2]
                    );
                },
                clock
            )
        );

        var betaCalls = 0;
        var catalogB = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    Interlocked.Increment(ref betaCalls);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([beta]);
                },
                clock
            )
        );

        (await catalogA.GetSnapshotAsync()).Keys.Should().Contain((FactTaxonomy.UsGaap, "AlphaV1"));
        (await catalogB.GetSnapshotAsync()).Keys.Should().Contain((FactTaxonomy.IfrsFull, "Beta"));

        catalogA.Invalidate();

        (await catalogA.GetSnapshotAsync())
            .Keys.Should()
            .BeEquivalentTo([(FactTaxonomy.UsGaap, "AlphaV2")]);
        (await catalogB.GetSnapshotAsync())
            .Keys.Should()
            .BeEquivalentTo([(FactTaxonomy.IfrsFull, "Beta")]);
        alphaCalls.Should().Be(2);
        betaCalls.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_NonNpgsqlProviderByDefault_BypassesCatalog()
    {
        var db = CreateDb();
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        db.Add(concept);
        await db.SaveChangesAsync();

        var loadCount = 0;
        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    Interlocked.Increment(ref loadCount);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([]);
                },
                new FakeTimeProvider()
            )
        );

        // Public 2-arg constructor on EF InMemory must bypass the catalog by default.
        var repo = new CountingFinancialConceptRepository(db, catalog);
        var keys = await repo.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);

        keys.Should().ContainSingle(k => k.Id == concept.Id);
        loadCount.Should().Be(0);
        repo.DbReadCount.Should().Be(1);
    }

    [Fact]
    public async Task ConstructorsAndDependencyInjection_PreserveOneArgNSubstituteAndOptionalCatalog()
    {
        var db = CreateDb();

        // 1-arg constructor and NSubstitute proxy creation stay intact.
        var oneArg = new FinancialConceptRepository(db);
        oneArg.Should().NotBeNull();
        var substitute = Substitute.For<FinancialConceptRepository>(db);
        substitute.Should().NotBeNull();

        // DI without AddFinancialConceptCatalog resolves FinancialConceptRepository cleanly.
        var dbNameWithout = Guid.NewGuid().ToString();
        var servicesWithout = new ServiceCollection();
        RegisterInMemoryFinancialDb(servicesWithout, dbNameWithout);
        servicesWithout.AddRepositoriesFrom(typeof(FinancialConceptRepository).Assembly);
        using (var sp = servicesWithout.BuildServiceProvider(validateScopes: true))
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetService<FinancialConceptCatalog>().Should().BeNull();
            var repoWithout =
                scope.ServiceProvider.GetRequiredService<FinancialConceptRepository>();
            repoWithout.Catalog.Should().BeNull();
        }

        // DI with AddFinancialConceptCatalog wires the singleton catalog and its fresh-scope loader.
        var dbNameWith = Guid.NewGuid().ToString();
        var servicesWith = new ServiceCollection();
        RegisterInMemoryFinancialDb(servicesWith, dbNameWith);
        servicesWith.AddRepositoriesFrom(typeof(FinancialConceptRepository).Assembly);
        servicesWith.AddFinancialConceptCatalog();
        using var spWith = servicesWith.BuildServiceProvider(validateScopes: true);

        using (var seedScope = spWith.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            seedDb.AddRange(
                new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" },
                new FinancialConcept { Taxonomy = FactTaxonomy.Dei, Tag = "DocumentType" },
                new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = "Revenue" },
                new FinancialConcept { Taxonomy = FactTaxonomy.Srt, Tag = "ProductOrServiceAxis" },
                new FinancialConcept { Taxonomy = FactTaxonomy.Invest, Tag = "InvestmentTypeAxis" },
                new FinancialConcept { Taxonomy = FactTaxonomy.Custom, Tag = "acme:ARR" }
            );
            await seedDb.SaveChangesAsync();
        }

        var catalog = spWith.GetRequiredService<FinancialConceptCatalog>();
        var snapshot = await catalog.GetSnapshotAsync();
        snapshot
            .Keys.Should()
            .BeEquivalentTo([
                (FactTaxonomy.UsGaap, "Revenues"),
                (FactTaxonomy.Dei, "DocumentType"),
                (FactTaxonomy.IfrsFull, "Revenue"),
                (FactTaxonomy.Srt, "ProductOrServiceAxis"),
                (FactTaxonomy.Invest, "InvestmentTypeAxis"),
            ]);
        snapshot.Keys.Should().NotContain((FactTaxonomy.Custom, "acme:ARR"));

        using var repoScope = spWith.CreateScope();
        var repoWith = repoScope.ServiceProvider.GetRequiredService<FinancialConceptRepository>();
        repoWith.Catalog.Should().BeSameAs(catalog);
    }

    [Fact]
    public async Task TryGetSnapshot_IsNonBlockingAndReflectsWarmAndInvalidatedStates()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var revenues = Key(FactTaxonomy.UsGaap, "Revenues");
        var loadCount = 0;

        var catalog = Track(
            new FinancialConceptCatalog(
                _ =>
                {
                    Interlocked.Increment(ref loadCount);
                    return Task.FromResult<IReadOnlyList<ConceptKey>>([revenues]);
                },
                clock
            )
        );

        // Cold: returns false immediately without invoking the loader.
        catalog.TryGetSnapshot(out var coldSnapshot).Should().BeFalse();
        coldSnapshot.Should().BeNull();
        loadCount.Should().Be(0);

        // After GetSnapshotAsync warms it: returns true with the loaded snapshot.
        _ = await catalog.GetSnapshotAsync();
        loadCount.Should().Be(1);

        catalog.TryGetSnapshot(out var warmSnapshot).Should().BeTrue();
        warmSnapshot.Should().ContainKey((FactTaxonomy.UsGaap, "Revenues"));
        warmSnapshot[(FactTaxonomy.UsGaap, "Revenues")].Should().Be(revenues);

        // Past TTL: returns false without initiating I/O or a background refresh.
        clock.Advance(TimeSpan.FromSeconds(120));
        catalog.TryGetSnapshot(out var expiredSnapshot).Should().BeFalse();
        expiredSnapshot.Should().BeNull();
        loadCount.Should().Be(1);

        // Once GetSnapshotAsync refreshes the snapshot, TryGetSnapshot succeeds again.
        _ = await catalog.GetSnapshotAsync();
        await catalog.WaitForInFlightRefreshAsync();
        loadCount.Should().Be(2);
        catalog.TryGetSnapshot(out var refreshedSnapshot).Should().BeTrue();
        refreshedSnapshot.Should().ContainKey((FactTaxonomy.UsGaap, "Revenues"));

        // After Invalidate: returns false again without invoking the loader.
        catalog.Invalidate();
        catalog.TryGetSnapshot(out var invalidatedSnapshot).Should().BeFalse();
        invalidatedSnapshot.Should().BeNull();
        loadCount.Should().Be(2);
    }

    [Fact]
    public void FinancialFactRepositories_ConstructorsAndDependencyInjection_PreserveOneArgAndOptionalCatalog()
    {
        var db = CreateDb();

        // 1-arg constructors stay intact.
        new FinancialFactRepository(db)
            .Catalog.Should()
            .BeNull();
        new StatementFactRepository(db).Catalog.Should().BeNull();

        // DI without AddFinancialConceptCatalog resolves both repositories with null catalog.
        var servicesWithout = new ServiceCollection();
        RegisterInMemoryFinancialDb(servicesWithout, Guid.NewGuid().ToString());
        servicesWithout.AddRepositoriesFrom(typeof(FinancialFactRepository).Assembly);
        using (var spWithout = servicesWithout.BuildServiceProvider(validateScopes: true))
        using (var scope = spWithout.CreateScope())
        {
            scope
                .ServiceProvider.GetRequiredService<FinancialFactRepository>()
                .Catalog.Should()
                .BeNull();
            scope
                .ServiceProvider.GetRequiredService<StatementFactRepository>()
                .Catalog.Should()
                .BeNull();
        }

        // DI with AddFinancialConceptCatalog wires the singleton catalog to both repositories.
        var servicesWith = new ServiceCollection();
        RegisterInMemoryFinancialDb(servicesWith, Guid.NewGuid().ToString());
        servicesWith.AddRepositoriesFrom(typeof(FinancialFactRepository).Assembly);
        servicesWith.AddFinancialConceptCatalog();
        using var spWith = servicesWith.BuildServiceProvider(validateScopes: true);
        var catalog = spWith.GetRequiredService<FinancialConceptCatalog>();
        using var repoScope = spWith.CreateScope();
        repoScope
            .ServiceProvider.GetRequiredService<FinancialFactRepository>()
            .Catalog.Should()
            .BeSameAs(catalog);
        repoScope
            .ServiceProvider.GetRequiredService<StatementFactRepository>()
            .Catalog.Should()
            .BeSameAs(catalog);
    }

    [Fact]
    public async Task Invalidate_WhileLoadInFlight_PreventsStaleLoadFromPublishing()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var staleKey = Key(FactTaxonomy.UsGaap, "StaleTag");
        var freshKey = Key(FactTaxonomy.UsGaap, "FreshTag");
        var firstLoadGate = new TaskCompletionSource<IReadOnlyList<ConceptKey>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstLoadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = 0;

        var catalog = Track(
            new FinancialConceptCatalog(
                async _ =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        firstLoadStarted.TrySetResult();
                        return await firstLoadGate.Task;
                    }
                    return [freshKey];
                },
                clock
            )
        );

        var coldCaller = catalog.GetSnapshotAsync().AsTask();
        await firstLoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        catalog.Invalidate();
        firstLoadGate.SetResult([staleKey]);
        var coldResult = await coldCaller;

        coldResult.Keys.Should().BeEquivalentTo([(FactTaxonomy.UsGaap, "FreshTag")]);
        var afterInvalidate = await catalog.GetSnapshotAsync();
        afterInvalidate.Keys.Should().BeEquivalentTo([(FactTaxonomy.UsGaap, "FreshTag")]);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task Invalidate_WithConcurrentCallersDuringColdAndBackgroundLoads_SerializesLoaderCallsWithZeroOverlap()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var staleCold = Key(FactTaxonomy.UsGaap, "StaleCold");
        var freshCold = Key(FactTaxonomy.UsGaap, "FreshCold");
        var staleBg = Key(FactTaxonomy.UsGaap, "StaleBackground");
        var freshBg = Key(FactTaxonomy.UsGaap, "FreshBackground");

        var coldGate = new TaskCompletionSource<IReadOnlyList<ConceptKey>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var coldStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var bgGate = new TaskCompletionSource<IReadOnlyList<ConceptKey>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var bgStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var calls = 0;
        var activeLoads = 0;
        var maxConcurrentLoads = 0;

        var catalog = Track(
            new FinancialConceptCatalog(
                async _ =>
                {
                    var current = Interlocked.Increment(ref activeLoads);
                    UpdateMax(ref maxConcurrentLoads, current);
                    try
                    {
                        var call = Interlocked.Increment(ref calls);
                        return call switch
                        {
                            1 => await WaitOnGate(coldStarted, coldGate),
                            2 => [freshCold],
                            3 => await WaitOnGate(bgStarted, bgGate),
                            _ => [freshBg],
                        };
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeLoads);
                    }
                },
                clock
            )
        );

        // Cold load blocked in flight while multiple invalidations and concurrent callers arrive.
        var initialColdCaller = catalog.GetSnapshotAsync().AsTask();
        await coldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        catalog.Invalidate();
        catalog.Invalidate();
        var postInvalidateColdCallers = Enumerable
            .Range(0, 8)
            .Select(_ => catalog.GetSnapshotAsync().AsTask())
            .ToArray();
        catalog.Invalidate();

        // While load #1 is still running, no overlapping second load may start.
        Volatile.Read(ref calls).Should().Be(1);
        Volatile.Read(ref maxConcurrentLoads).Should().Be(1);

        coldGate.SetResult([staleCold]);

        var coldResults = await Task.WhenAll(postInvalidateColdCallers.Prepend(initialColdCaller));
        coldResults
            .Should()
            .AllSatisfy(snapshot =>
                snapshot.Keys.Should().BeEquivalentTo([(FactTaxonomy.UsGaap, "FreshCold")])
            );
        Volatile.Read(ref calls).Should().Be(2);
        Volatile.Read(ref maxConcurrentLoads).Should().Be(1);

        // Advance past 60s to start a background refresh, then invalidate repeatedly while it runs.
        clock.Advance(TimeSpan.FromSeconds(61));
        var staleServe = await catalog.GetSnapshotAsync();
        staleServe.Keys.Should().BeEquivalentTo([(FactTaxonomy.UsGaap, "FreshCold")]);
        await bgStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        catalog.Invalidate();
        var postInvalidateBgCallers = Enumerable
            .Range(0, 8)
            .Select(_ => catalog.GetSnapshotAsync().AsTask())
            .ToArray();
        catalog.Invalidate();

        Volatile.Read(ref calls).Should().Be(3);
        Volatile.Read(ref maxConcurrentLoads).Should().Be(1);

        bgGate.SetResult([staleBg]);

        var bgResults = await Task.WhenAll(postInvalidateBgCallers);
        bgResults
            .Should()
            .AllSatisfy(snapshot =>
                snapshot.Keys.Should().BeEquivalentTo([(FactTaxonomy.UsGaap, "FreshBackground")])
            );
        Volatile.Read(ref calls).Should().Be(4);
        Volatile.Read(ref maxConcurrentLoads).Should().Be(1);
    }

    [Fact]
    public async Task Dispose_DuringInvalidatedInFlightLoad_ExitsCleanlyWithoutStartingAnotherLoad()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var gate = new TaskCompletionSource<IReadOnlyList<ConceptKey>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var observedToken = CancellationToken.None;

        var catalog = new FinancialConceptCatalog(
            async ct =>
            {
                Interlocked.Increment(ref calls);
                observedToken = ct;
                started.TrySetResult();
                return await gate.Task;
            },
            clock
        );

        var coldCaller = catalog.GetSnapshotAsync().AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        catalog.Invalidate();
        catalog.Dispose();
        observedToken.IsCancellationRequested.Should().BeTrue();

        // Even if the in-flight loader finishes returning rows instead of throwing OCE,
        // disposal must terminate the loop without starting a reload for the new generation.
        gate.SetResult([Key(FactTaxonomy.UsGaap, "StaleTag")]);

        var result = await coldCaller.WaitAsync(TimeSpan.FromSeconds(5));
        await catalog.WaitForInFlightRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));

        result.Should().BeNull();
        calls.Should().Be(1);
        (await catalog.GetSnapshotAsync()).Should().BeNull();
        calls.Should().Be(1);
    }

    private static async Task<IReadOnlyList<ConceptKey>> WaitOnGate(
        TaskCompletionSource started,
        TaskCompletionSource<IReadOnlyList<ConceptKey>> gate
    )
    {
        started.TrySetResult();
        return await gate.Task;
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int observed;
        while ((observed = Volatile.Read(ref target)) < candidate)
        {
            if (Interlocked.CompareExchange(ref target, candidate, observed) == observed)
                return;
        }
    }

    private T Track<T>(T disposable)
        where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private EquiblesFinancialDbContext CreateDb(bool withTrackingTransactions = false)
    {
        var builder = new DbContextOptionsBuilder<EquiblesFinancialDbContext>().UseInMemoryDatabase(
            Guid.NewGuid().ToString()
        );
        if (withTrackingTransactions)
            builder.ReplaceService<IDbContextTransactionManager, TrackingTransactionManager>();

        var db = new EquiblesFinancialDbContext(
            builder.Options,
            new IModuleConfiguration[] { new FinancialFactsTestModuleConfiguration() }
        );
        db.Database.EnsureCreated();
        return Track(db);
    }

    private static void RegisterInMemoryFinancialDb(IServiceCollection services, string dbName)
    {
        services.AddSingleton(
            new ModuleConfigurationSet<EquiblesFinancialDbContext>([
                new FinancialFactsTestModuleConfiguration(),
            ])
        );
        services.AddDbContext<EquiblesFinancialDbContext>(options =>
            options.UseInMemoryDatabase(dbName)
        );
    }

    private static ConceptKey Key(FactTaxonomy taxonomy, string tag) =>
        new(Guid.NewGuid(), taxonomy, tag);

    private sealed class CountingFinancialConceptRepository : FinancialConceptRepository
    {
        public CountingFinancialConceptRepository(EquiblesFinancialDbContext dbContext)
            : base(dbContext) { }

        public CountingFinancialConceptRepository(
            EquiblesFinancialDbContext dbContext,
            FinancialConceptCatalog catalog
        )
            : base(dbContext, catalog) { }

        public CountingFinancialConceptRepository(
            EquiblesFinancialDbContext dbContext,
            FinancialConceptCatalog catalog,
            bool allowNonNpgsqlCatalog
        )
            : base(dbContext, catalog, allowNonNpgsqlCatalog) { }

        public int DbReadCount { get; private set; }

        public override IQueryable<FinancialConcept> GetAll()
        {
            DbReadCount++;
            return base.GetAll();
        }
    }

    // EF Core's InMemoryTransactionManager leaves CurrentTransaction null even after
    // BeginTransactionAsync; this test double tracks the active transaction so the
    // repository's real CurrentTransaction guard is exercised without Postgres.
    private sealed class TrackingTransactionManager : IDbContextTransactionManager
    {
        public IDbContextTransaction CurrentTransaction { get; private set; }

        public IDbContextTransaction BeginTransaction()
        {
            var tx = new TrackingTransaction(this);
            CurrentTransaction = tx;
            return tx;
        }

        public Task<IDbContextTransaction> BeginTransactionAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(BeginTransaction());

        public void CommitTransaction() => CurrentTransaction = null;

        public Task CommitTransactionAsync(CancellationToken cancellationToken = default)
        {
            CurrentTransaction = null;
            return Task.CompletedTask;
        }

        public void RollbackTransaction() => CurrentTransaction = null;

        public Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
        {
            CurrentTransaction = null;
            return Task.CompletedTask;
        }

        public void ResetState() => CurrentTransaction = null;

        public Task ResetStateAsync(CancellationToken cancellationToken = default)
        {
            CurrentTransaction = null;
            return Task.CompletedTask;
        }

        private sealed class TrackingTransaction(TrackingTransactionManager owner)
            : IDbContextTransaction
        {
            public Guid TransactionId { get; } = Guid.NewGuid();

            public void Commit() => owner.CommitTransaction();

            public Task CommitAsync(CancellationToken cancellationToken = default) =>
                owner.CommitTransactionAsync(cancellationToken);

            public void Rollback() => owner.RollbackTransaction();

            public Task RollbackAsync(CancellationToken cancellationToken = default) =>
                owner.RollbackTransactionAsync(cancellationToken);

            public void Dispose()
            {
                if (ReferenceEquals(owner.CurrentTransaction, this))
                    owner.CurrentTransaction = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
