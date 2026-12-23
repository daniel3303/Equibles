using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The holder list's change log as the migration installs it: the triggers add one row per key per
/// committed writing transaction, compaction keeps every digest, and the digests vouch for
/// nothing without every trigger enabled and a live holdings worker heartbeat.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HolderListChangeRepositoryTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly string[] Keys =
    [
        HolderListChangeKeys.Nport,
        HolderListChangeKeys.Links,
        HolderListChangeKeys.Successions,
    ];

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await Beat();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Two statements on two N-PORT tables in one transaction move the key once; a rolled-back
    // write moves nothing, and no other key moves.
    [Fact]
    public async Task GetDigests_MoveOncePerCommittedTransactionAndNeverOnARollback()
    {
        var before = await Digests();
        await using (var write = fixture.CreateDbContext())
        {
            await using var transaction = await write.Database.BeginTransactionAsync();
            await write.Set<FundSeries>().ExecuteDeleteAsync();
            await write.Set<NportFiling>().ExecuteDeleteAsync();
            await transaction.CommitAsync();
        }
        var committed = await Digests();
        await using (var write = fixture.CreateDbContext())
        {
            await using var transaction = await write.Database.BeginTransactionAsync();
            await write.Set<HolderRollup>().ExecuteDeleteAsync();
            await transaction.RollbackAsync();
        }
        var rolledBack = await Digests();

        committed[HolderListChangeKeys.Nport].Should().Be(before[HolderListChangeKeys.Nport] + 1);
        committed[HolderListChangeKeys.Links].Should().Be(before[HolderListChangeKeys.Links]);
        rolledBack.Should().BeEquivalentTo(committed);
    }

    // EF wraps each SaveChanges inside a transaction in a savepoint. A write rolled back to its
    // savepoint takes its guard with it, so the next write in the transaction still moves the key.
    [Fact]
    public async Task GetDigests_AWriteAfterARolledBackSavepointMovesTheKeyOnce()
    {
        var before = await Digests();
        await using (var write = fixture.CreateDbContext())
        {
            await using var transaction = await write.Database.BeginTransactionAsync();
            await transaction.CreateSavepointAsync("first");
            await write.Set<HolderSuccession>().ExecuteDeleteAsync();
            await transaction.RollbackToSavepointAsync("first");
            await write.Set<HolderSuccession>().ExecuteDeleteAsync();
            await transaction.CommitAsync();
        }

        (await Digests())[HolderListChangeKeys.Successions]
            .Should()
            .Be(before[HolderListChangeKeys.Successions] + 1);
    }

    [Fact]
    public async Task Compact_FoldsEachKeysRowsIntoOneAndKeepsEveryDigest()
    {
        for (var write = 0; write < 3; write++)
        {
            await using var context = fixture.CreateDbContext();
            await context.Set<HolderSuccession>().ExecuteDeleteAsync();
        }
        var before = await Digests();

        await using (var context = fixture.CreateDbContext())
            await new HolderListChangeRepository(context).Compact();

        (await Digests()).Should().BeEquivalentTo(before);
        await using var verify = fixture.CreateDbContext();
        (
            await verify
                .Set<HolderListChange>()
                .GroupBy(change => change.Key)
                .CountAsync(group => group.Count() > 1)
        )
            .Should()
            .Be(0);
    }

    // A database missing any trigger cannot vouch for a digest, so none is returned. DDL is
    // transactional, so the dropped trigger comes back with the rollback.
    [Fact]
    public async Task GetDigests_WithATriggerMissingVouchesForNothing()
    {
        await using var context = fixture.CreateDbContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlRawAsync(
            "DROP TRIGGER \"HolderListChange_FundSeries\" ON \"FundSeries\";"
        );

        var digests = await new HolderListChangeRepository(context).GetDigests(Keys);

        digests.Should().BeNull();
        await transaction.RollbackAsync();
    }

    // Triggers alone are not enough: until a holdings worker of this release beats, an older one
    // may still be committing a 13F rollup after its positions, so nothing is cached.
    [Fact]
    public async Task GetDigests_WithoutAWriterHeartbeatVouchesForNothing()
    {
        await using (var context = fixture.CreateDbContext())
            await new HolderListChangeRepository(context).RetireHeartbeat();

        (await TryDigests()).Should().BeNull();

        await Beat();
        (await TryDigests()).Should().NotBeNull();
    }

    // A worker that died without withdrawing its beat stops vouching once the lease runs out.
    [Theory]
    [InlineData(HolderListChangeKeys.WriterLeaseSeconds + 1, false)]
    [InlineData(HolderListChangeKeys.WriterLeaseSeconds - 10, true)]
    public async Task GetDigests_VouchOnlyWhileTheHeartbeatIsWithinItsLease(
        int ageSeconds,
        bool vouched
    )
    {
        await using (var context = fixture.CreateDbContext())
            await context.Database.ExecuteSqlRawAsync(
                """
                UPDATE "HolderListChange" SET "Weight" = extract(epoch FROM now())::bigint - {0}
                WHERE "Key" = {1}
                """,
                ageSeconds,
                HolderListChangeKeys.Writer
            );

        (await TryDigests() != null).Should().Be(vouched);
    }

    // The beat writes only the log, which has no trigger, so a cached list keeps its version.
    [Fact]
    public async Task Heartbeat_MovesNoDigestAndKeepsOneRow()
    {
        var before = await Digests();

        await Beat();
        await Beat();

        (await Digests()).Should().BeEquivalentTo(before);
        await using var verify = fixture.CreateDbContext();
        (
            await verify
                .Set<HolderListChange>()
                .CountAsync(change => change.Key == HolderListChangeKeys.Writer)
        )
            .Should()
            .Be(1);
    }

    // Two workers overlapping in a rollout each insert a beat; compaction keeps the newest only.
    [Fact]
    public async Task Compact_KeepsOnlyTheNewestHeartbeat()
    {
        await using (var context = fixture.CreateDbContext())
            await context.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO "HolderListChange" ("Key", "Weight")
                VALUES ({0}, extract(epoch FROM now())::bigint - 30)
                """,
                HolderListChangeKeys.Writer
            );
        var before = await Digests();

        await using (var context = fixture.CreateDbContext())
            await new HolderListChangeRepository(context).Compact();

        (await Digests()).Should().BeEquivalentTo(before);
        await using var verify = fixture.CreateDbContext();
        var beats = await verify
            .Database.SqlQueryRaw<long>(
                """
                SELECT extract(epoch FROM now())::bigint - "Weight" AS "Value"
                FROM "HolderListChange" WHERE "Key" = {0}
                """,
                HolderListChangeKeys.Writer
            )
            .ToListAsync();
        beats.Should().ContainSingle().Which.Should().BeLessThan(30);
    }

    // A trigger that does not fire in a normal session (disabled, or replica-only) misses writes,
    // so the digests vouch for nothing; one that always fires still counts.
    [Theory]
    [InlineData(
        """ALTER TABLE "FundSeries" DISABLE TRIGGER "HolderListChange_FundSeries";""",
        false
    )]
    [InlineData(
        """ALTER TABLE "FundSeries" ENABLE REPLICA TRIGGER "HolderListChange_FundSeries";""",
        false
    )]
    [InlineData(
        """ALTER TABLE "FundSeries" ENABLE ALWAYS TRIGGER "HolderListChange_FundSeries";""",
        true
    )]
    public async Task GetDigests_VouchOnlyWhileEveryTriggerFires(string alter, bool vouched)
    {
        await using var context = fixture.CreateDbContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlRawAsync(alter);

        var digests = await new HolderListChangeRepository(context).GetDigests(Keys);

        (digests != null).Should().Be(vouched);
        await transaction.RollbackAsync();
    }

    // Every statement of the read sees the snapshot its first one took: a write committed between
    // two of them is invisible, and the read itself cannot write.
    [Fact]
    public async Task ReadInOneSnapshot_ReadsOneSnapshotAndWritesNothing()
    {
        await using var context = fixture.CreateDbContext();
        var repository = new HolderListChangeRepository(context);

        var (own, first, second, refused) = await repository.ReadInOneSnapshot(
            async (snapshot, token) =>
            {
                var before = await context.Set<HolderListChange>().CountAsync(token);
                await Beat(retire: true);
                var after = await context.Set<HolderListChange>().CountAsync(token);
                var write = async () =>
                    await context.Database.ExecuteSqlRawAsync(
                        """DELETE FROM "HolderListChange" """,
                        token
                    );
                var error = await write.Should().ThrowAsync<Npgsql.PostgresException>();
                return (snapshot, before, after, error.Which.SqlState);
            }
        );

        own.Should().BeTrue();
        second.Should().Be(first, "the retired beat committed after the snapshot was taken");
        refused.Should().Be("25006", "the read runs read only");
        (await TryDigests()).Should().BeNull("the retirement committed");
    }

    // Inside a caller's transaction the snapshot is the caller's, so the read is told so.
    [Fact]
    public async Task ReadInOneSnapshot_InsideACallersTransactionIsNotItsOwn()
    {
        await using var context = fixture.CreateDbContext();
        await using var transaction = await context.Database.BeginTransactionAsync();

        var own = await new HolderListChangeRepository(context).ReadInOneSnapshot(
            (snapshot, _) => Task.FromResult(snapshot)
        );

        own.Should().BeFalse();
    }

    private async Task Beat(bool retire = false)
    {
        await using var context = fixture.CreateDbContext();
        var repository = new HolderListChangeRepository(context);
        await (retire ? repository.RetireHeartbeat() : repository.Heartbeat());
    }

    private async Task<IReadOnlyDictionary<string, long>> TryDigests()
    {
        await using var context = fixture.CreateDbContext();
        return await new HolderListChangeRepository(context).GetDigests(Keys);
    }

    private async Task<IReadOnlyDictionary<string, long>> Digests()
    {
        await using var context = fixture.CreateDbContext();
        var digests = await new HolderListChangeRepository(context).GetDigests(Keys);
        digests.Should().NotBeNull();
        return digests;
    }
}
