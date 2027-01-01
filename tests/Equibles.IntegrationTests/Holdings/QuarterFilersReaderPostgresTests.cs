using System.Data.Common;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Quarters' 13F filers shared between requests, on a database whose triggers keep the change log.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public sealed class QuarterFilersReaderPostgresTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly Q1 = new(2026, 3, 31);
    private static readonly DateOnly Q2 = new(2026, 6, 30);
    private static readonly DateOnly Q3 = new(2026, 9, 30);
    private static readonly DateOnly Q4 = new(2026, 12, 31);
    private static readonly DateOnly SixYearsBack = new(2020, 9, 30);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly FilingReads _reads = new();
    private readonly InstitutionalHolder _early = new() { Cik = "1", Name = "Early filer" };
    private readonly InstitutionalHolder _late = new() { Cik = "2", Name = "Late filer" };

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = fixture.CreateDbContext();
        db.AddRange(_early, _late);
        db.AddRange(new[] { SixYearsBack, Q1, Q2, Q3 }.Select(quarter => Filing(_early, quarter)));
        await db.SaveChangesAsync();
        // The holdings worker's beat that lets the change log vouch for a shared read.
        await new HolderListChangeRepository(db).Heartbeat();
    }

    public Task DisposeAsync()
    {
        _cache.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("stored")]
    [InlineData("amended")]
    [InlineData("deleted")]
    public async Task Read_SharesAQuarterUntilOneOfItsFilingsIsWritten(string change)
    {
        await using var write = fixture.CreateDbContext();
        var filing = Filing(_late, Q2, positions: change == "amended" ? 0 : 5);
        if (change != "stored")
        {
            write.Add(filing);
            await write.SaveChangesAsync();
        }
        async Task<bool> LateHasFiled()
        {
            await using var db = Context();
            return (await Reader(db).Read([Q2]))[Q2].HasFiledEvidence(_late.Id);
        }

        var before = await LateHasFiled();
        (await LateHasFiled()).Should().Be(before);
        _reads.Quarters.Should().HaveCount(1, "the second request takes the shared quarter");

        if (change == "stored")
            write.Add(filing);
        else if (change == "amended")
            filing.PositionCount = 5;
        else
            write.Remove(filing);
        await write.SaveChangesAsync();

        before.Should().Be(change == "deleted");
        (await LateHasFiled()).Should().Be(change != "deleted");
    }

    // The filing is in the rows the first reader gets but not in the revision it read before them. Under that revision
    // the older snapshot would count the filer as reporting without the positions it cannot see yet.
    [Fact]
    public async Task Read_AFilingCommittedDuringTheRead_IsNotSharedWithAnOlderSnapshot()
    {
        await using var older = fixture.CreateDbContext();
        var changes = new HolderListChangeRepository(older);
        await changes.ReadInOneSnapshot(
            async (_, token) =>
            {
                var digests = await changes.GetDigests([HolderListChangeKeys.Filings], token);
                _reads.BeforeNext = async () =>
                {
                    await using var write = fixture.CreateDbContext();
                    write.Add(Filing(_late, Q2));
                    await write.SaveChangesAsync(token);
                };
                await using (var db = Context())
                    (await Reader(db).Read([Q2], token))[Q2].HasFiled(_late.Id).Should().BeTrue();

                var snapshot = await Reader(older).ReadInSnapshot(digests, [Q2], token);

                snapshot[Q2].HasFiled(_early.Id).Should().BeTrue();
                snapshot[Q2].HasFiled(_late.Id).Should().BeFalse();
                return true;
            }
        );
    }

    // Moving a filing from a cached quarter into an uncached one between the pre-read revision
    // check and ReadMissing must not return the filing in both quarters.
    [Fact]
    public async Task Read_AFilingMovedFromCachedQuarterToUncachedQuarterMidRead_IsNotDoubleCounted()
    {
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(Filing(_late, Q2));
            await seed.SaveChangesAsync();
        }

        // Warm Q2 in cache while leaving Q3 uncached.
        await using (var warm = Context())
            (await Reader(warm).Read([Q2]))[Q2].HasFiled(_late.Id).Should().BeTrue();

        _reads.BeforeNext = async () =>
        {
            await using var write = fixture.CreateDbContext();
            await write
                .Set<InstitutionalFiling>()
                .Where(f => f.InstitutionalHolderId == _late.Id && f.ReportDate == Q2)
                .ExecuteUpdateAsync(set => set.SetProperty(f => f.ReportDate, Q3));
        };

        await using (var db = Context())
        {
            var result = await Reader(db).Read([Q2, Q3]);

            result[Q2]
                .HasFiled(_late.Id)
                .Should()
                .BeFalse("stale cached Q2 must be invalidated when a filing moves into Q3");
            result[Q3].HasFiled(_late.Id).Should().BeTrue("the moved filing must appear in Q3");
        }

        // Subsequent read reuses the consistent retry results without hitting the database again.
        await using (var verify = Context())
        {
            var cached = await Reader(verify).Read([Q2, Q3]);
            cached[Q2].HasFiled(_late.Id).Should().BeFalse();
            cached[Q3].HasFiled(_late.Id).Should().BeTrue();
        }

        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q2 }, new[] { Q3 }, new[] { Q2, Q3 } },
                options => options.WithStrictOrdering()
            );
    }

    // If the change log stops vouching during a partial-cache read while a cached quarter changes,
    // fall back to a single uncached read of every requested quarter.
    [Fact]
    public async Task Read_ChangeLogLostMidReadAfterCrossQuarterMove_FallsBackToSingleConsistentRead()
    {
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(Filing(_late, Q2));
            await seed.SaveChangesAsync();
        }

        await using (var warm = Context())
            (await Reader(warm).Read([Q2]))[Q2].HasFiled(_late.Id).Should().BeTrue();

        _reads.BeforeNext = async () =>
        {
            await using var write = fixture.CreateDbContext();
            await write
                .Set<InstitutionalFiling>()
                .Where(f => f.InstitutionalHolderId == _late.Id && f.ReportDate == Q2)
                .ExecuteUpdateAsync(set => set.SetProperty(f => f.ReportDate, Q3));
            await new HolderListChangeRepository(write).RetireHeartbeat();
        };

        await using (var db = Context())
        {
            var result = await Reader(db).Read([Q2, Q3]);

            result[Q2].HasFiled(_late.Id).Should().BeFalse();
            result[Q3].HasFiled(_late.Id).Should().BeTrue();
        }

        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q2 }, new[] { Q3 }, new[] { Q2, Q3 } },
                options => options.WithStrictOrdering()
            );
    }

    [Theory]
    [InlineData("""DELETE FROM "HolderListChange" WHERE "Key" = 'writer'""")]
    [InlineData("""ALTER TABLE "InstitutionalFiling" DISABLE TRIGGER USER""")]
    [InlineData(
        """ALTER TABLE "InstitutionalHolding" ENABLE TRIGGER "HolderListChange_InstitutionalHoldingUpdate" """
    )]
    public async Task Read_OnceTheChangeLogCannotVouch_ReadsEveryTime(string loss)
    {
        await using var db = Context();
        await Reader(db).Read([Q2]);
        // Rolled back at the end, so the triggers stay on for the other tests.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(loss);
        db.Add(Filing(_late, Q2));
        await db.SaveChangesAsync();

        (await Reader(db).Read([Q2]))[Q2].HasFiled(_late.Id).Should().BeTrue();
        await Reader(db).Read([Q2]);

        _reads.Quarters.Should().HaveCount(3);
    }

    [Fact]
    public async Task Read_OverlappingRequests_ReadOnlyTheQuartersStillMissing()
    {
        await using var db = Context();
        await Reader(db).Read([Q1, Q2]);
        var filers = await Reader(db).Read([Q2, Q3]);
        await Reader(db).Read([Q1, Q2, Q3]);

        filers.Keys.Should().BeEquivalentTo([Q2, Q3]);
        filers.Values.Should().OnlyContain(quarter => quarter.HasFiled(_early.Id));
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q1, Q2 }, new[] { Q3 } },
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public async Task Read_AnOlderHistoricalQuarter_IsSharedUntilAFilingIsWritten()
    {
        async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> ReadQuarters(
            params DateOnly[] quarters
        )
        {
            await using var db = Context();
            return await Reader(db).Read(quarters);
        }

        var first = await ReadQuarters(SixYearsBack, Q3);
        var second = await ReadQuarters(SixYearsBack, Q3);

        first.Values.Should().OnlyContain(quarter => quarter.HasFiled(_early.Id));
        first[SixYearsBack].HasFiledEvidence(_late.Id).Should().BeFalse();
        second[SixYearsBack].HasFiledEvidence(_late.Id).Should().BeFalse();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { SixYearsBack, Q3 } },
                options => options.WithStrictOrdering()
            );

        await using var write = fixture.CreateDbContext();
        write.Add(Filing(_late, SixYearsBack));
        await write.SaveChangesAsync();

        var refreshed = await ReadQuarters(SixYearsBack, Q3);
        var reshared = await ReadQuarters(SixYearsBack);

        refreshed[SixYearsBack].HasFiledEvidence(_late.Id).Should().BeTrue();
        reshared[SixYearsBack].HasFiledEvidence(_late.Id).Should().BeTrue();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { SixYearsBack, Q3 }, new[] { SixYearsBack } },
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public async Task Read_InsertIntoQ4_BumpsOnlyQ4KeyAndServesQ3FromMemoWithoutDbRereads()
    {
        async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> ReadQuarters(
            params DateOnly[] quarters
        )
        {
            await using var db = Context();
            return await Reader(db).Read(quarters);
        }

        await ReadQuarters(Q3, Q4);
        var q3Before = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.QuarterFilings(Q3)
        );
        var q4Before = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.QuarterFilings(Q4)
        );
        var globalBefore = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.Filings
        );

        await using (var write = fixture.CreateDbContext())
        {
            write.Add(Filing(_late, Q4));
            await write.SaveChangesAsync();
        }

        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q4)))
            .Should()
            .Be(q4Before + 1);
        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q3)))
            .Should()
            .Be(q3Before);
        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.Filings))
            .Should()
            .Be(globalBefore + 1);

        var q3Only = await ReadQuarters(Q3);
        q3Only[Q3].HasFiled(_early.Id).Should().BeTrue();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q3, Q4 } },
                options => options.WithStrictOrdering(),
                "Q3 stays in ChangeGatedMemo with zero DB re-reads"
            );

        var both = await ReadQuarters(Q3, Q4);
        both[Q4].HasFiled(_late.Id).Should().BeTrue();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q3, Q4 }, new[] { Q4 } },
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public async Task Read_UpdateMovingReportDate_BumpsBothQuartersAndKeepsOtherQuartersCached()
    {
        async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> ReadQuarters(
            params DateOnly[] quarters
        )
        {
            await using var db = Context();
            return await Reader(db).Read(quarters);
        }

        await ReadQuarters(Q1, Q2, Q3);
        var q1Before = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.QuarterFilings(Q1)
        );
        var q2Before = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.QuarterFilings(Q2)
        );
        var q3Before = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.QuarterFilings(Q3)
        );

        await using (var write = fixture.CreateDbContext())
        {
            await write
                .Set<InstitutionalFiling>()
                .Where(f => f.InstitutionalHolderId == _early.Id && f.ReportDate == Q2)
                .ExecuteUpdateAsync(set => set.SetProperty(f => f.ReportDate, Q3));
        }

        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q1)))
            .Should()
            .Be(q1Before);
        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q2)))
            .Should()
            .Be(q2Before + 1);
        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q3)))
            .Should()
            .Be(q3Before + 1);

        var refreshed = await ReadQuarters(Q1, Q2, Q3);
        refreshed[Q1].HasFiled(_early.Id).Should().BeTrue();
        refreshed[Q2].HasFiled(_early.Id).Should().BeFalse();
        refreshed[Q3].HasFiled(_early.Id).Should().BeTrue();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q1, Q2, Q3 }, new[] { Q2, Q3 } },
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public async Task Read_UpdateSameQuarterAndDelete_BumpOnlyThatQuarterAndNoOpUpdateMovesNothing()
    {
        async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> ReadQuarters(
            params DateOnly[] quarters
        )
        {
            await using var db = Context();
            return await Reader(db).Read(quarters);
        }

        await ReadQuarters(Q1, Q2);
        var q1Before = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.QuarterFilings(Q1)
        );
        var q2Before = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.QuarterFilings(Q2)
        );

        // No-op update moves no per-quarter key.
        await using (var write = fixture.CreateDbContext())
        {
            await write
                .Set<InstitutionalFiling>()
                .Where(f => f.ReportDate == Q2)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(f => f.PositionCount, f => f.PositionCount)
                );
        }

        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q1)))
            .Should()
            .Be(q1Before);
        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q2)))
            .Should()
            .Be(q2Before);

        // Changing a column on Q2 bumps only Q2.
        await using (var write = fixture.CreateDbContext())
        {
            await write
                .Set<InstitutionalFiling>()
                .Where(f => f.ReportDate == Q2)
                .ExecuteUpdateAsync(set => set.SetProperty(f => f.PositionCount, 0));
        }

        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q1)))
            .Should()
            .Be(q1Before);
        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q2)))
            .Should()
            .Be(q2Before + 1);
        (await ReadQuarters(Q1, Q2))[Q2].HasFiledEvidence(_early.Id).Should().BeFalse();

        // Deleting Q2 bumps only Q2.
        await using (var write = fixture.CreateDbContext())
        {
            await write
                .Set<InstitutionalFiling>()
                .Where(f => f.ReportDate == Q2)
                .ExecuteDeleteAsync();
        }

        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q1)))
            .Should()
            .Be(q1Before);
        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.QuarterFilings(Q2)))
            .Should()
            .Be(q2Before + 2);
        (await ReadQuarters(Q1, Q2))[Q2].HasFiled(_early.Id).Should().BeFalse();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q1, Q2 }, new[] { Q2 }, new[] { Q2 } },
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public async Task Read_TruncateInstitutionalFiling_BumpsTruncateKeyAndInvalidatesCachedQuarters()
    {
        async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> ReadQuarters(
            params DateOnly[] quarters
        )
        {
            await using var db = Context();
            return await Reader(db).Read(quarters);
        }

        (await ReadQuarters(Q2, Q3))[Q2].HasFiled(_early.Id).Should().BeTrue();
        var truncatedBefore = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.FilingsTruncated
        );
        var globalBefore = await HolderListChangeLog.DigestOf(
            fixture,
            HolderListChangeKeys.Filings
        );

        await using (var write = fixture.CreateDbContext())
            await write.Database.ExecuteSqlRawAsync("""TRUNCATE "InstitutionalFiling" """);

        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.FilingsTruncated))
            .Should()
            .Be(truncatedBefore + 1);
        (await HolderListChangeLog.DigestOf(fixture, HolderListChangeKeys.Filings))
            .Should()
            .Be(globalBefore + 1);

        var after = await ReadQuarters(Q2, Q3);
        after[Q2].HasFiled(_early.Id).Should().BeFalse();
        after[Q3].HasFiled(_early.Id).Should().BeFalse();
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q2, Q3 }, new[] { Q2, Q3 } },
                options => options.WithStrictOrdering()
            );
    }

    [Fact]
    public async Task Triggers_KeepLegacyHolderListChangeCountExactAndInstallDistinctQuarterFilersPrefix()
    {
        await using var db = fixture.CreateDbContext();
        var legacyCount = await db
            .Database.SqlQueryRaw<long>(
                """
                SELECT count(*) AS "Value"
                FROM pg_trigger
                WHERE tgname LIKE 'HolderListChange\_%' AND NOT tgisinternal AND tgenabled IN ('O', 'A')
                """
            )
            .SingleAsync();
        var quarterFilersCount = await db
            .Database.SqlQueryRaw<long>(
                """
                SELECT count(*) AS "Value"
                FROM pg_trigger
                WHERE tgname LIKE 'QuarterFilersChange\_%' AND NOT tgisinternal AND tgenabled = 'A'
                """
            )
            .SingleAsync();

        legacyCount.Should().Be(HolderListChangeKeys.TriggerCount);
        quarterFilersCount.Should().Be(4);
    }

    [Theory]
    [InlineData(
        """ALTER TABLE "InstitutionalFiling" DISABLE TRIGGER "QuarterFilersChange_InstitutionalFilingInsert" """,
        """ALTER TABLE "InstitutionalFiling" ENABLE ALWAYS TRIGGER "QuarterFilersChange_InstitutionalFilingInsert" """
    )]
    [InlineData(
        """DROP TRIGGER "QuarterFilersChange_InstitutionalFilingInsert" ON "InstitutionalFiling" """,
        """
            CREATE TRIGGER "QuarterFilersChange_InstitutionalFilingInsert"
                AFTER INSERT ON "InstitutionalFiling" REFERENCING NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION "QuarterFilersChange_FilingRows"();
            ALTER TABLE "InstitutionalFiling" ENABLE ALWAYS TRIGGER "QuarterFilersChange_InstitutionalFilingInsert";
            """
    )]
    public async Task Read_WhenPerQuarterTriggersAreDisabledOrDropped_FallsBackToGlobalFilingsKey(
        string breakTrigger,
        string restoreTrigger
    )
    {
        async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> ReadQuarters(
            params DateOnly[] quarters
        )
        {
            await using var db = Context();
            return await Reader(db).Read(quarters);
        }

        await ReadQuarters(Q2, Q3);

        try
        {
            await using (var ddl = fixture.CreateDbContext())
                await ddl.Database.ExecuteSqlRawAsync(breakTrigger);

            await using (var check = fixture.CreateDbContext())
            {
                var digests = await new HolderListChangeRepository(check).GetDigests([
                    HolderListChangeKeys.Filings,
                    HolderListChangeKeys.FilingsTruncated,
                    HolderListChangeKeys.QuarterFilings(Q2),
                    HolderListChangeKeys.QuarterFilings(Q3),
                ]);
                digests.Should().NotBeNull("legacy 20 triggers are still enabled");
                digests
                    .Keys.Should()
                    .NotContain(key =>
                        key.StartsWith(
                            HolderListChangeKeys.QuarterFilersTriggerGeneration,
                            StringComparison.Ordinal
                        )
                    );
            }

            await using (var write = fixture.CreateDbContext())
            {
                write.Add(Filing(_late, Q2));
                await write.SaveChangesAsync();
            }

            var refreshed = await ReadQuarters(Q2, Q3);
            refreshed[Q2].HasFiled(_late.Id).Should().BeTrue("fallback must never serve stale Q2");
            var reshared = await ReadQuarters(Q2, Q3);
            reshared[Q2].HasFiled(_late.Id).Should().BeTrue();

            // A separate committed write to Q4 bumps the global institutional_filings key and
            // invalidates Q3 while per-quarter triggers are absent/disabled.
            await using (var write = fixture.CreateDbContext())
            {
                write.Add(Filing(_late, Q4));
                await write.SaveChangesAsync();
            }

            await ReadQuarters(Q3);

            _reads
                .Quarters.Should()
                .BeEquivalentTo(
                    new[] { new[] { Q2, Q3 }, new[] { Q2, Q3 }, new[] { Q3 } },
                    options => options.WithStrictOrdering()
                );
        }
        finally
        {
            await using var restore = fixture.CreateDbContext();
            await restore.Database.ExecuteSqlRawAsync(restoreTrigger);
        }
    }

    [Fact]
    public async Task Read_WhenPerQuarterTriggerIsDisabledWrittenAndReenabled_InvalidatesStaleCache()
    {
        await using var db = Context();
        (await Reader(db).Read([Q2]))[Q2].HasFiled(_late.Id).Should().BeFalse();

        // Rolled back at the end so triggers stay intact for the remaining tests.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "InstitutionalFiling" DISABLE TRIGGER "QuarterFilersChange_InstitutionalFilingInsert" """
        );
        db.Add(Filing(_late, Q2));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "InstitutionalFiling" ENABLE ALWAYS TRIGGER "QuarterFilersChange_InstitutionalFilingInsert" """
        );

        var refreshed = await Reader(db).Read([Q2]);
        refreshed[Q2]
            .HasFiled(_late.Id)
            .Should()
            .BeTrue(
                "re-enabling advances the trigger generation and invalidates pre-disable cache"
            );
        _reads
            .Quarters.Should()
            .BeEquivalentTo(
                new[] { new[] { Q2 }, new[] { Q2 } },
                options => options.WithStrictOrdering()
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Triggers_DateOnlyBounds_MoveReadersPerQuarterKeys(bool maximum)
    {
        var date = maximum ? DateOnly.MaxValue : DateOnly.MinValue;
        var key = HolderListChangeKeys.QuarterFilings(date);
        var before = await HolderListChangeLog.DigestOf(fixture, key);

        await using (var write = fixture.CreateDbContext())
        {
            var filing = Filing(_late, Q3);
            filing.AccessionNumber = $"{_late.Cik}-{date:yyyyMMdd}";
            filing.ReportDate = date;
            write.Add(filing);
            await write.SaveChangesAsync();
        }

        (await HolderListChangeLog.DigestOf(fixture, key)).Should().Be(before + 1);
    }

    [Fact]
    public async Task Migration_DownAndIdempotentUp_DropsAndRestoresPerQuarterTriggersCleanly()
    {
        await using var db = fixture.CreateDbContext();
        var generator = db.GetService<IMigrationsSqlGenerator>();
        var migration = new TrackQuarterFilersChanges();
        await using var transaction = await db.Database.BeginTransactionAsync();

        foreach (var command in generator.Generate(migration.DownOperations))
            await db.Database.ExecuteSqlRawAsync(command.CommandText);

        var afterDown = await db
            .Database.SqlQueryRaw<long>(
                """
                SELECT count(*) AS "Value"
                FROM pg_trigger
                WHERE tgname LIKE 'QuarterFilersChange\_%' AND NOT tgisinternal
                """
            )
            .SingleAsync();
        var legacyAfterDown = await db
            .Database.SqlQueryRaw<long>(
                """
                SELECT count(*) AS "Value"
                FROM pg_trigger
                WHERE tgname LIKE 'HolderListChange\_%' AND NOT tgisinternal AND tgenabled IN ('O', 'A')
                """
            )
            .SingleAsync();
        afterDown.Should().Be(0);
        legacyAfterDown.Should().Be(HolderListChangeKeys.TriggerCount);

        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var command in generator.Generate(migration.UpOperations))
                await db.Database.ExecuteSqlRawAsync(command.CommandText);
        }

        var afterUp = await db
            .Database.SqlQueryRaw<long>(
                """
                SELECT count(*) AS "Value"
                FROM pg_trigger
                WHERE tgname LIKE 'QuarterFilersChange\_%' AND NOT tgisinternal AND tgenabled = 'A'
                """
            )
            .SingleAsync();
        afterUp.Should().Be(4);
    }

    [Fact]
    public async Task Form13FContributor_WithPerQuarterKeys_KeepsQuarterFilingsHashAndSnapshotFilersCachedOnUnrelatedQuarterWrite()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "QFTR",
            Name: "Quarter Filers Corp.",
            Cik: "0000000991"
        );
        var scope = new StockOwnershipScope
        {
            Stock = stock,
            ListedTicker = "QFTR",
            Anchor = new StockQuarterAnchor { ReportDate = Q3, PreviousReportDate = Q2 },
            Today = Q4,
        };

        async Task<(string Version, IReadOnlyDictionary<DateOnly, QuarterFilers> Filers)> ReadAll()
        {
            await using var db = Context();
            var contributor = new Form13FContributor(
                new(db),
                new(db),
                memoryCache: _cache,
                changeRepository: new(db)
            );
            var keys = contributor.ChangeKeys(scope).ToList();
            keys.Should()
                .Contain([
                    HolderListChangeKeys.Filings,
                    HolderListChangeKeys.FilingsTruncated,
                    HolderListChangeKeys.QuarterFilings(Q2),
                    HolderListChangeKeys.QuarterFilings(Q3),
                ]);
            var digests = await new HolderListChangeRepository(db).GetDigests(keys);
            var snapshotScope = new StockOwnershipScope
            {
                Stock = stock,
                ListedTicker = "QFTR",
                Anchor = scope.Anchor,
                Today = Q4,
                ChangeDigests = digests,
            };
            var version = await contributor.ReadVersion(snapshotScope);
            var filers = await Reader(db).ReadInSnapshot(digests, [Q2, Q3], CancellationToken.None);
            return (version, filers);
        }

        var first = await ReadAll();
        first.Version.Should().NotBeNull();
        var readsAfterPrime = _reads.Quarters.Count;
        readsAfterPrime
            .Should()
            .Be(2, "one GetQuarterFilingsHash read and one Get13FFilingEvidence read");

        // Writing an unrelated Q4 filing leaves both memos cached for [Q2, Q3].
        await using (var write = fixture.CreateDbContext())
        {
            write.Add(Filing(_late, Q4));
            await write.SaveChangesAsync();
        }

        var second = await ReadAll();
        second.Version.Should().Be(first.Version);
        _reads.Quarters.Count.Should().Be(readsAfterPrime);

        // Writing Q3 invalidates both GetQuarterFilingsHash and Q3 QuarterFilers, keeping Q2 cached.
        await using (var write = fixture.CreateDbContext())
        {
            write.Add(Filing(_late, Q3));
            await write.SaveChangesAsync();
        }

        var third = await ReadAll();
        third.Version.Should().NotBe(first.Version);
        third.Filers[Q3].HasFiled(_late.Id).Should().BeTrue();
        _reads
            .Quarters.Skip(readsAfterPrime)
            .Should()
            .BeEquivalentTo(
                new[] { new[] { Q2, Q3 }, new[] { Q3 } },
                options => options.WithStrictOrdering()
            );
    }

    private EquiblesFinancialDbContext Context() =>
        fixture.CreateDbContext(options => options.AddInterceptors(_reads));

    private QuarterFilersReader Reader(EquiblesFinancialDbContext db) =>
        new(new(db), new(db), _cache);

    private static InstitutionalFiling Filing(
        InstitutionalHolder holder,
        DateOnly quarter,
        int positions = 5
    ) =>
        new()
        {
            AccessionNumber = $"{holder.Cik}-{quarter:yyyyMMdd}",
            InstitutionalHolderId = holder.Id,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            FilingType = FilingType.Form13F,
            PositionCount = positions,
        };

    // The quarters of each statement that reads the filings, and a write to commit right before the next one.
    private sealed class FilingReads : DbCommandInterceptor
    {
        public List<DateOnly[]> Quarters { get; } = [];

        public Func<Task> BeforeNext { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                command.CommandText.Contains("FROM \"InstitutionalFiling\"")
                && command.Parameters.Cast<DbParameter>().FirstOrDefault(p => p.Value is DateOnly[])
                    is { Value: DateOnly[] dates }
            )
            {
                Quarters.Add(dates);
                var write = BeforeNext;
                BeforeNext = null;
                if (write != null)
                    await write();
            }
            return result;
        }
    }
}
