using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>
/// Writers that only key their rows by a listing hold the directory together; a directory write
/// still runs alone.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class EquityIssuerRepositoryDirectoryHoldTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Hold_WritersOfTwoIssuers_HoldAtOnceAndADirectoryWriteWaitsForBoth()
    {
        var first = await Seed("AAA");
        var second = await Seed("BBB");
        await using var a = new Writer(fixture);
        await using var b = new Writer(fixture);
        await using var directory = new Writer(fixture);
        await using var late = new Writer(fixture);

        await using var holdA = await a.Repository.BeginDirectoryIdentityHold(first);
        var holdingB = b.Repository.BeginDirectoryIdentityHold(second);
        await using var holdB = await holdingB.WaitAsync(Wait);

        var writing = directory.Repository.BeginDirectoryIdentityWrite();
        await WaitUntilBlocked(directory, a, b);
        // A hold asked for now queues behind the waiting write, so holders never starve it.
        var holding = late.Repository.BeginDirectoryIdentityHold();
        await WaitUntilBlocked(late, directory);
        await holdA.CommitAsync();
        await WaitUntilBlocked(directory, b);
        writing.IsCompleted.Should().BeFalse();
        await holdB.CommitAsync();

        await using var write = await writing.WaitAsync(Wait);
        holding.IsCompleted.Should().BeFalse();
        await write.CommitAsync();
        await using var lateHold = await holding.WaitAsync(Wait);
    }

    [Fact]
    public async Task Hold_SameIssuer_WaitsForItsRowAndReadsWhatTheFirstWriterLeft()
    {
        var issuer = await Seed("AAA");
        await using var first = new Writer(fixture);
        await using var second = new Writer(fixture);
        await using var firstHold = await first.Repository.BeginDirectoryIdentityHold(issuer);
        var loaded = await first.Repository.GetForUpdate(issuer);
        loaded.Presentation.Listing.Security.SharesOutstanding = 42;
        await first.Repository.SaveChanges();

        var holding = second.Repository.BeginDirectoryIdentityHold(issuer);
        await WaitUntilBlocked(second, first);
        await firstHold.CommitAsync();

        await using var secondHold = await holding.WaitAsync(Wait);
        var current = await second.Repository.GetForUpdate(issuer);
        current.Presentation.Listing.Security.SharesOutstanding.Should().Be(42);
    }

    [Fact]
    public async Task Hold_WaitedForADirectoryWrite_ReadsTheIdentityItLeft()
    {
        var issuer = await Seed("AAA");
        await using var directory = new Writer(fixture);
        await using var holder = new Writer(fixture);
        await using var write = await directory.Repository.BeginDirectoryIdentityWrite();
        var loaded = await directory.Repository.GetForUpdate(issuer);
        loaded.Presentation.Listing.Active = false;
        await directory.Repository.SaveChanges();

        var holding = holder.Repository.BeginDirectoryIdentityHold(issuer);
        await WaitUntilBlocked(holder, directory);
        await write.CommitAsync();

        await using var hold = await holding.WaitAsync(Wait);
        var current = await holder.Repository.GetForUpdate(issuer);
        current.Presentation.Listing.Active.Should().BeFalse();
    }

    // Two holders asking for the write lock would each wait for the other, so the first one to ask
    // is refused, through any repository of the transaction.
    [Fact]
    public async Task Write_AfterOnlyAHold_IsRefused()
    {
        await using var writer = new Writer(fixture);
        await using var hold = await writer.Repository.BeginDirectoryIdentityHold();

        var sameTransaction = new EquityIssuerRepository(writer.Context);
        var upgrade = () => sameTransaction.BeginDirectoryIdentityWrite();

        await upgrade.Should().ThrowAsync<InvalidOperationException>().WithMessage("*deadlock*");
    }

    [Fact]
    public async Task Hold_InsideADirectoryWrite_KeepsTheWriteLock()
    {
        await using var writer = new Writer(fixture);
        await using var other = new Writer(fixture);
        await using var write = await writer.Repository.BeginDirectoryIdentityWrite();

        (await writer.Repository.BeginDirectoryIdentityHold()).Should().BeNull();
        (await writer.Repository.BeginDirectoryIdentityWrite()).Should().BeNull();

        var holding = other.Repository.BeginDirectoryIdentityHold();
        await WaitUntilBlocked(other, writer);
        await write.CommitAsync();
        await using var hold = await holding.WaitAsync(Wait);
    }

    private async Task<Guid> Seed(string ticker)
    {
        await using var context = fixture.CreateDbContext();
        var issuer = EquityIssuerSeed.Create(Ticker: ticker, Name: ticker);
        context.Add(issuer);
        await context.SaveChangesAsync();
        return issuer.Id;
    }

    // Returns once the waiter's backend is blocked by exactly these backends.
    private async Task WaitUntilBlocked(Writer waiter, params Writer[] blockers)
    {
        await using var observer = fixture.CreateDbContext();
        var expected = blockers.Select(blocker => blocker.Pid).Order().ToArray();
        var deadline = DateTime.UtcNow + Wait;
        int[] blocking;
        do
        {
            blocking = await observer
                .Database.SqlQuery<int>(
                    $"""SELECT unnest(pg_blocking_pids({waiter.Pid})) AS "Value" """
                )
                .ToArrayAsync();
            if (blocking.Distinct().Order().SequenceEqual(expected))
                return;
            await Task.Delay(20);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException(
            $"Backend {waiter.Pid} waited for [{string.Join(", ", blocking)}], not [{string.Join(", ", expected)}]."
        );
    }

    private sealed class Writer : IAsyncDisposable
    {
        public Writer(ParadeDbFixture fixture)
        {
            Context = fixture.CreateDbContext();
            Context.Database.OpenConnection();
            Pid = ((NpgsqlConnection)Context.Database.GetDbConnection()).ProcessID;
            Repository = new EquityIssuerRepository(Context);
        }

        public EquiblesFinancialDbContext Context { get; }
        public EquityIssuerRepository Repository { get; }
        public int Pid { get; }

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }
}
