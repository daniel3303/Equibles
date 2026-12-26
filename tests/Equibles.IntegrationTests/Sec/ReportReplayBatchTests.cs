using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories.Models;

namespace Equibles.IntegrationTests.Sec;

public class ReportReplayBatchTests
{
    private static readonly DateOnly Day = new(2026, 1, 1);

    private static ReportCopy Copy(int group, int id, int attempts = 0) =>
        new()
        {
            Key = new ReportKey(new Guid(group, 0, 0, new byte[8]), DocumentType.EsefReport, Day),
            DocumentId = new Guid(id, 0, 0, new byte[8]),
            Attempts = attempts,
        };

    [Fact]
    public void Admit_PrioritizesLowerAttemptsThenOnePerGroupEvenWhenAlreadyFull()
    {
        var batch = new ReportReplayBatch(Day);
        var large = Enumerable
            .Range(1, ReportReplayBatch.Capacity)
            .Select(id => Copy(1, id))
            .ToList();
        batch.Admit([Copy(2, 10000, 1)]);
        batch.Admit(large);
        batch.Admit([Copy(3, 10001), Copy(3, 10002)]);
        batch.Admit([Copy(4, 10003)]);

        batch.Eligible.Should().Be(ReportReplayBatch.Capacity + 4);
        batch.Truncated.Should().Be(4);
        var selected = batch.Candidates.ToList();
        selected
            .Should()
            .HaveCount(ReportReplayBatch.Capacity)
            .And.OnlyContain(c => c.Attempts == 0);
        selected.Take(3).Select(c => c.Key).Distinct().Should().HaveCount(3);
        selected.Skip(3).Take(2).Select(c => c.Key).Distinct().Should().HaveCount(2);
        selected
            .Select(c => c.DocumentId)
            .Distinct()
            .Should()
            .HaveCount(ReportReplayBatch.Capacity);
    }

    [Fact]
    public void Admit_OverflowRotatesGroupsWithoutAnyReservationAndIgnoresScanOrder()
    {
        var first = new ReportReplayBatch(Day);
        var reversed = new ReportReplayBatch(Day);
        var tomorrow = new ReportReplayBatch(Day.AddDays(1));
        var end = ReportReplayBatch.Capacity * 2;
        for (var i = 1; i <= end; i++)
        {
            first.Admit([Copy(i, i)]);
            reversed.Admit([Copy(end + 1 - i, end + 1 - i)]);
            tomorrow.Admit([Copy(i, i)]);
        }

        var ids = first.Candidates.Select(c => c.DocumentId).ToArray();
        reversed.Candidates.Select(c => c.DocumentId).Should().Equal(ids);
        var next = tomorrow.Candidates.Select(c => c.DocumentId).ToArray();
        next.Except(ids).Should().NotBeEmpty();
        next.Take(5).Intersect(ids.Take(5)).Should().BeEmpty();
    }

    [Fact]
    public void Admit_RotatesTiesInsideEachGroupAndKeepsASelectedIdOnlyOnce()
    {
        var today = new ReportReplayBatch(Day);
        var next = new ReportReplayBatch(Day.AddDays(1));
        ReportCopy[] copies = [Copy(1, 1), Copy(1, 2), Copy(1, 3)];
        today.Admit(copies);
        today.Admit([Copy(2, 1)]);
        next.Admit(copies);
        today.Candidates.Should().HaveCount(3);
        next.Candidates.First().DocumentId.Should().Be(today.Candidates.Skip(1).First().DocumentId);
    }
}
