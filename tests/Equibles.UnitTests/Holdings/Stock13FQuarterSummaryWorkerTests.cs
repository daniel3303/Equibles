using Equibles.Holdings.HostedService;
using Equibles.Holdings.Repositories.Models;

namespace Equibles.UnitTests.Holdings;

public class Stock13FQuarterSummaryWorkerTests
{
    // Every round checks each stored book before it rebuilds any, so only a round that may have left some due is
    // followed at once.
    [Theory]
    [InlineData(12, 0, 5)]
    [InlineData(3, 0, 60)]
    [InlineData(0, 0, 60)]
    [InlineData(0, 40, 5)]
    public void UntilNextRound_FollowsAtOnceOnlyARoundThatMayHaveLeftBooksDue(
        int probed,
        int retired,
        int seconds
    )
    {
        var batch = new Stock13FQuarterSummaryBatch
        {
            Supported = true,
            BooksProbed = probed,
            Published = probed,
            Retired = retired,
        };

        Stock13FQuarterSummaryWorker
            .UntilNextRound(batch, 12)
            .Should()
            .Be(TimeSpan.FromSeconds(seconds));
    }

    [Fact]
    public void UntilNextRound_WithoutTheSchemaWaitsLongest()
    {
        Stock13FQuarterSummaryWorker
            .UntilNextRound(new Stock13FQuarterSummaryBatch(), 12)
            .Should()
            .Be(TimeSpan.FromMinutes(5));
    }
}
