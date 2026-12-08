using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The holder list's change log as the migration installs it: the triggers add one row per key per
/// committed writing transaction, and compaction keeps every digest.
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

    public Task InitializeAsync() => fixture.ResetAsync();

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

    private async Task<IReadOnlyDictionary<string, long>> Digests()
    {
        await using var context = fixture.CreateDbContext();
        var digests = await new HolderListChangeRepository(context).GetDigests(Keys);
        digests.Should().NotBeNull();
        return digests;
    }
}
