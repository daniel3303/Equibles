using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The holdings worker's change log duty: each tick beats the writer heartbeat that turns holder
/// list caching on, compaction runs only on its own ticks, and a stopping worker withdraws its beat.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HolderListChangeWorkerTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly string[] Keys = [HolderListChangeKeys.Successions];

    private ServiceProvider _services;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _services = new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => fixture.CreateDbContext())
            .AddScoped<HolderListChangeRepository>()
            .BuildServiceProvider();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task Tick_BeatsEveryTimeAndCompactsOnlyWhenDue()
    {
        for (var write = 0; write < 3; write++)
        {
            await using var context = fixture.CreateDbContext();
            await context.Set<HolderSuccession>().ExecuteDeleteAsync();
        }
        var rows = await RowsOf(HolderListChangeKeys.Successions);
        rows.Should().BeGreaterThanOrEqualTo(3);
        var worker = Worker();

        await worker.Tick(compact: false, CancellationToken.None);

        var digests = await Digests();
        digests.Should().NotBeNull("the beat vouches for the digests");
        (await RowsOf(HolderListChangeKeys.Successions)).Should().Be(rows);

        await worker.Tick(compact: true, CancellationToken.None);

        (await Digests()).Should().BeEquivalentTo(digests);
        (await RowsOf(HolderListChangeKeys.Successions)).Should().Be(1);
        (await RowsOf(HolderListChangeKeys.Writer)).Should().Be(1);
    }

    // A worker stopped for a rollback stops caching at once instead of after the lease.
    [Fact]
    public async Task StopAsync_WithdrawsTheHeartbeat()
    {
        var worker = Worker();
        await worker.Tick(compact: false, CancellationToken.None);
        (await Digests()).Should().NotBeNull();

        await worker.StopAsync(CancellationToken.None);

        (await Digests()).Should().BeNull();
        (await RowsOf(HolderListChangeKeys.Writer)).Should().Be(0);
    }

    private HolderListChangeWorker Worker() =>
        new(
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<HolderListChangeWorker>.Instance
        );

    private async Task<IReadOnlyDictionary<string, long>> Digests()
    {
        await using var context = fixture.CreateDbContext();
        return await new HolderListChangeRepository(context).GetDigests(Keys);
    }

    private async Task<int> RowsOf(string key)
    {
        await using var context = fixture.CreateDbContext();
        return await context.Set<HolderListChange>().CountAsync(change => change.Key == key);
    }
}
