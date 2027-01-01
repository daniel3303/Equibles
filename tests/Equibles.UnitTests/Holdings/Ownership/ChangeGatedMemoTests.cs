using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.Data.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.UnitTests.Holdings.Ownership;

public class ChangeGatedMemoTests
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private int _computed;

    private Task<int> Compute() => Task.FromResult(++_computed);

    [Fact]
    public async Task Get_ReusesTheValueWhileTheDigestStandsStill()
    {
        var first = await ChangeGatedMemo.Get(_cache, "key", "7", Compute);
        var second = await ChangeGatedMemo.Get(_cache, "key", "7", Compute);

        second.Should().Be(first);
        _computed.Should().Be(1);
    }

    // A committed write moves the digest, so the value is read again and stored under the new one.
    [Fact]
    public async Task Get_ReadsTheValueAgainOnceTheDigestMoves()
    {
        await ChangeGatedMemo.Get(_cache, "key", "7", Compute);

        var moved = await ChangeGatedMemo.Get(_cache, "key", "8", Compute);
        var again = await ChangeGatedMemo.Get(_cache, "key", "8", Compute);

        moved.Should().Be(2);
        again.Should().Be(2);
    }

    // Without a digest nothing proves the tables stood still, so every read computes.
    [Fact]
    public async Task Get_WithoutADigestNeverReuses()
    {
        await ChangeGatedMemo.Get(_cache, "key", null, Compute);
        await ChangeGatedMemo.Get(_cache, "key", null, Compute);

        _computed.Should().Be(2);
    }

    [Fact]
    public void TriggerGeneration_MatchesRequestedPrefixIndependently()
    {
        var digests = new Dictionary<string, long>
        {
            [HolderListChangeKeys.PositionTriggerGeneration + "10:1"] = 1,
            [HolderListChangeKeys.QuarterFilersTriggerGeneration + "20:2"] = 1,
        };

        ChangeGatedMemo
            .TriggerGeneration(digests)
            .Should()
            .Be(HolderListChangeKeys.PositionTriggerGeneration + "10:1");
        ChangeGatedMemo
            .TriggerGeneration(digests, HolderListChangeKeys.QuarterFilersTriggerGeneration)
            .Should()
            .Be(HolderListChangeKeys.QuarterFilersTriggerGeneration + "20:2");
        ChangeGatedMemo
            .TriggerGeneration(
                new Dictionary<string, long>
                {
                    [HolderListChangeKeys.PositionTriggerGeneration + "10:1"] = 1,
                },
                HolderListChangeKeys.QuarterFilersTriggerGeneration
            )
            .Should()
            .BeNull();
    }
}
