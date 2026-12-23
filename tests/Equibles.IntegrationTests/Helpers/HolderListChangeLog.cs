using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>A key's digest read straight from the holder list's change log.</summary>
public static class HolderListChangeLog
{
    // Summed in the database, which needs neither the trigger check nor a worker heartbeat.
    public static async Task<long> DigestOf(ParadeDbFixture fixture, string key)
    {
        await using var context = fixture.CreateDbContext();
        return await context
            .Set<HolderListChange>()
            .Where(change => change.Key == key)
            .SumAsync(change => change.Weight);
    }
}
