using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The replay rewrites the table that carries the search index, so the chunks it may write an hour
/// are the contract.
/// </summary>
public class ChunkReplayPacerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private readonly ChunkReplayPacer _pacer = new(
        new ChunkReplayOptions { ChunksPerHour = 1_200, IntervalMinutes = 5 }
    );

    [Fact]
    public void Allowance_LargeDocumentsAllDay_KeepsToTheHourlyPace()
    {
        var written = 0;
        for (var cycle = 0; cycle < 12 * 24; cycle++)
        {
            var now = Start.AddMinutes(5 * cycle);
            if (_pacer.Allowance(now) == 0)
                continue;
            _pacer.Record(new ChunkReplayCycle { ChunksWritten = 350 }, now);
            written += 350;
        }

        written.Should().BeInRange(1_200 * 23, (1_200 * 24) + 350);
    }

    [Fact]
    public void Allowance_AfterALongPause_IsNotMadeUpForInOneCycle()
    {
        _pacer.Allowance(Start).Should().Be(100);

        _pacer.Allowance(Start.AddHours(10)).Should().Be(200);
    }

    [Fact]
    public void Settle_DocumentThatNeverGetsItsEmbeddings_IsForgottenAfterADay()
    {
        var embedded = Guid.NewGuid();
        var stuck = Guid.NewGuid();
        var cycle = new ChunkReplayCycle();
        cycle.Replaced.AddRange([embedded, stuck]);
        _pacer.Record(cycle, Start);

        _pacer.Settle([embedded], Start.AddHours(1));
        _pacer.AwaitingEmbedding.Should().Equal(stuck);

        _pacer.Settle([], Start.AddHours(25));
        _pacer.AwaitingEmbedding.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0.5, 10)]
    [InlineData(0.95, 19)]
    [InlineData(1, 20)]
    public void Percentile_TakesTheNearestRank(double share, double expected)
    {
        var values = Enumerable.Range(1, 20).Select(value => (double)value).ToList();

        ChunkReplayWorker.Percentile(values, share).Should().Be(expected);
        ChunkReplayWorker.Percentile([], share).Should().BeNull();
    }
}
