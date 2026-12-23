using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.UnitTests.Holdings.Ownership;

public class HolderSourceRowsMemoTests
{
    private const string Key = "stock-ownership:funds:lane";

    // More rows than the row store holds, as a widely held stock's fund lane has.
    private static readonly IReadOnlyList<StockHolderRow> Rows = Enumerable
        .Range(0, 12)
        .Select(series => OwnershipRows.Fund($"S{series:D9}", 1_000 + series))
        .ToList();

    private int _reads;

    private Task<IReadOnlyList<StockHolderRow>> Read()
    {
        _reads++;
        return Task.FromResult(Rows);
    }

    // The rows were rejected by the row limit, yet a repeat under the same gate reads no rows and
    // gets the same version; a moved gate reads them again.
    [Fact]
    public async Task ReadVersion_KeepsTheVersionUnderItsGateWhenTheRowsDoNotFit()
    {
        using var memo = new HolderSourceRowsMemo(
            new MemoryCache(new MemoryCacheOptions { SizeLimit = 10 })
        );

        var first = await HolderSourceRowsMemo.ReadVersion(memo, Key, "gate-1", Read);
        var repeat = await HolderSourceRowsMemo.ReadVersion(memo, Key, "gate-1", Read);

        first.Rows.Should().BeSameAs(Rows);
        repeat.Rows.Should().BeNull();
        repeat.Version.Should().Be(first.Version);
        _reads.Should().Be(1);

        var moved = await HolderSourceRowsMemo.ReadVersion(memo, Key, "gate-2", Read);

        moved.Rows.Should().BeSameAs(Rows);
        _reads.Should().Be(2);
    }

    // Rows that fit are handed back whole, so a rebuild needs no second read.
    [Fact]
    public async Task ReadVersion_ReturnsTheRowsWhileTheyAreHeld()
    {
        using var memo = new HolderSourceRowsMemo();

        var first = await HolderSourceRowsMemo.ReadVersion(memo, Key, "gate-1", Read);
        var repeat = await HolderSourceRowsMemo.ReadVersion(memo, Key, "gate-1", Read);

        repeat.Rows.Should().BeSameAs(first.Rows);
        repeat.Version.Should().Be(first.Version);
        _reads.Should().Be(1);
    }
}
