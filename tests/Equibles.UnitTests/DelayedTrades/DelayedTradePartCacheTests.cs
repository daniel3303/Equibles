using System.Security.Cryptography;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.Integrations.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: a kept part is answered only when its bytes hash to the read the ledger recorded; pruning keeps only
/// the sessions named; no market code or part name can place a file outside the cache.
/// </summary>
public class DelayedTradePartCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"part-cache-test-{Guid.NewGuid():N}"
    );

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static DelayedTradePart Part(DateOnly day, string name) =>
        new(
            name,
            day,
            day.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc),
            $"https://example.com/{name}"
        );

    [Fact]
    public void AKeptPart_IsAnsweredOnlyForTheHashItWasReadWith()
    {
        var cache = new DelayedTradePartCache(_root);
        var part = Part(new DateOnly(2026, 12, 7), "DETR-posttrade-2026-12-07T10_00.json.gz");
        byte[] content = [0x1f, 0x8b, 1, 2, 3];
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));

        cache.Keep("xetra", part, content);

        cache.Read("xetra", part, sha).Should().Equal(content);
        cache.Read("xetra", part, new string('0', 64)).Should().BeNull();
        cache
            .Read("xetra", part, null)
            .Should()
            .BeNull("a part the venue no longer served has no hash");
        cache.Read("euronext-paris", part, sha).Should().BeNull();
    }

    [Fact]
    public void Prune_KeepsOnlyTheSessionsNamed()
    {
        var cache = new DelayedTradePartCache(_root);
        var older = Part(new DateOnly(2026, 12, 4), "a.json.gz");
        var kept = Part(new DateOnly(2026, 12, 7), "b.json.gz");
        byte[] content = [1];
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        cache.Keep("xetra", older, content);
        cache.Keep("xetra", kept, content);

        cache.Prune("xetra", [new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 8)]);

        cache.Read("xetra", older, sha).Should().BeNull();
        cache.Read("xetra", kept, sha).Should().Equal(content);
    }

    [Theory]
    [InlineData("xetra", "../escape.json.gz")]
    [InlineData("xetra", "a/b.json.gz")]
    [InlineData("..", "a.json.gz")]
    public void ATokenThatCouldLeaveTheCache_IsRefused(string market, string name)
    {
        var cache = new DelayedTradePartCache(_root);

        var act = () => cache.Keep(market, Part(new DateOnly(2026, 12, 7), name), [1]);

        act.Should().Throw<ArgumentException>();
    }
}
