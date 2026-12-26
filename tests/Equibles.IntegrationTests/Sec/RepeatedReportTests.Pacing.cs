using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

public partial class RepeatedReportTests
{
    // Advance only short waits. The cancellation timer for an in-flight operation
    // stays armed until the worker disposes it at the end of the drain.
    private sealed class ReplayClock : TimeProvider
    {
        private long _ticks;
        public List<IServiceProvider> Scopes { get; } = [];
        public List<TimeSpan> Waits { get; } = [];
        public bool ActiveScopesDuringWait { get; private set; }
        public Action OnWait { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);

        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            if (dueTime > TimeSpan.FromMinutes(1))
                return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
            foreach (var scope in Scopes)
            {
                try
                {
                    scope.GetService(typeof(IServiceProvider));
                    ActiveScopesDuringWait = true;
                }
                catch (ObjectDisposedException) { }
            }
            Scopes.Clear();
            Waits.Add(dueTime);
            Advance(dueTime);
            OnWait?.Invoke();
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private async Task<Guid> Older(DateOnly period, int attempts = 0)
    {
        var old = await Save("Revenue 1270", Later, period);
        await Retain(old, Inline, 6, attempts);
        await Save("Revenue 1250", First, period);
        return old;
    }

    [Theory]
    [InlineData("Disabled")]
    [InlineData("Deadline")]
    [InlineData("Cancelled")]
    public async Task Pass_StopWhileWaiting_RestartOnlyReplaysOutstandingWork(string reason)
    {
        await SeedCompany();
        await Older(Period);
        await Older(Period.AddYears(-1));
        using var cancel = new CancellationTokenSource();
        var live = new RepeatedReportOptions { MarkStored = true };
        var clock = new ReplayClock();
        clock.OnWait = () =>
        {
            if (reason == "Disabled")
                live.MarkStored = false;
            if (reason == "Deadline")
                clock.Advance(TimeSpan.FromHours(4));
            if (reason == "Cancelled")
                cancel.Cancel();
        };

        var pass = () => Pass(clock: clock, live: live, token: cancel.Token);
        if (reason == "Cancelled")
            await pass.Should().ThrowAsync<OperationCanceledException>();
        else
        {
            var result = await pass();
            result["StopReason"].Should().Be(reason);
            result["Attempted"].Should().Be(1);
            result["Deferred"].Should().Be(1);
        }

        clock.Waits.Should().ContainSingle();
        clock.ActiveScopesDuringWait.Should().BeFalse();
        (await DbContext.Set<Document>().CountAsync(d => d.NormalizedContentVersion == 6))
            .Should()
            .Be(1);
        var restarted = await Pass();
        restarted["Eligible"].Should().Be(1);
        restarted["Attempted"].Should().Be(1);
        restarted["Deferred"].Should().Be(0);
    }

    [Fact]
    public async Task Pass_DisabledWhileWaitingForRowLock_DoesNotReserveAnotherAttempt()
    {
        await SeedCompany();
        await Older(Period);
        var second = await Older(Period.AddYears(-1), attempts: 1);
        var live = new RepeatedReportOptions { MarkStored = true };
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ReplayClock();
        await using var tx = await DbContext.Database.BeginTransactionAsync();
        clock.OnWait = () =>
        {
            DbContext.Database.ExecuteSqlInterpolated(
                $"""SELECT "Id" FROM "Document" WHERE "Id" = {second} FOR UPDATE"""
            );
            locked.SetResult();
        };
        var pass = Pass(clock: clock, live: live);
        await locked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await WaitForBlockedWriter(pass);
        live.MarkStored = false;
        await tx.CommitAsync();
        var result = await pass.WaitAsync(TimeSpan.FromSeconds(30));
        result["StopReason"].Should().Be("Disabled");
        result["Starts"].Should().Be(2);
        result["Attempted"].Should().Be(1);
        result["Deferred"].Should().Be(1);
        (await Stored(second)).NormalizedContentAttempts.Should().Be(1);
    }

    [Fact]
    public async Task Pass_ScanFailure_LeavesDeferredCountUnknown()
    {
        await SeedCompany();
        await Save(Text, First);
        await Save(Corrected, Later);
        var files = Substitute.For<Equibles.Media.BusinessLogic.IFileManager>();
        files
            .OpenRead(Arg.Any<Equibles.Media.Data.Models.File>())
            .Returns<Task<Stream>>(_ =>
                throw new InvalidOperationException("Comparison unavailable")
            );

        var result = await Pass(files: files);

        result["ScanComplete"].Should().Be(false);
        result["ScanFailed"].Should().Be(1);
        result["Deferred"].Should().BeNull();
    }

    [Fact]
    public async Task Pass_ConversionAndWaitShareTheFourHourDeadline()
    {
        await SeedCompany();
        await Older(Period);
        await Older(Period.AddYears(-1));
        var clock = new ReplayClock();
        var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        converter
            .Convert(Arg.Any<string>())
            .Returns(_ =>
            {
                clock.Advance(TimeSpan.FromHours(4));
                return "Revenue 1250";
            });

        var result = await Pass(clock: clock, converter: converter);

        result["StopReason"].Should().Be("Deadline");
        result["Attempted"].Should().Be(1);
        result["Deferred"].Should().Be(1);
        clock.Waits.Should().BeEmpty();
    }

    [Fact]
    public async Task Pass_UnexpectedFailurePausesSiblingsButAllowsOtherPeriods()
    {
        await SeedCompany();
        await Older(Period);
        var sibling = await Save("Revenue 1210", Later.AddDays(1));
        await Retain(sibling, Inline, 6);
        var other = await Older(Period.AddYears(-1), attempts: 1);
        var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        converter.Convert(Arg.Any<string>()).Returns("  ", "Revenue 1250");

        var result = await Pass(converter: converter);

        result["Eligible"].Should().Be(3);
        result["Attempted"].Should().Be(2);
        result["Failed"].Should().Be(1);
        result["Changed"].Should().Be(1);
        result["Deferred"].Should().Be(2);
        (await Stored(other)).NormalizedContentAttempts.Should().Be(0);
        (await DbContext.Set<Document>().SumAsync(d => d.NormalizedContentAttempts)).Should().Be(1);
    }

    [Fact]
    public async Task Pass_FiveFailuresEvenWithASkippedFile_StopOnlyAfterAllGroupsAreScanned()
    {
        await SeedCompany();
        var clock = new ReplayClock();
        var expected = new ReportReplayBatch(DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime));
        for (var index = 0; index < 7; index++)
        {
            var period = Period.AddYears(-index);
            var id = await Older(period);
            expected.Admit([
                new ReportCopy
                {
                    DocumentId = id,
                    Key = new ReportKey(_company.Id, DocumentType.EsefAnnualReport, period),
                },
            ]);
        }
        var skip = expected.Candidates.Skip(1).First().DocumentId;
        clock.OnWait = () =>
        {
            if (clock.Waits.Count == 1)
            {
                using var other = Fixture.CreateDbContext();
                other
                    .Set<Document>()
                    .Where(d => d.Id == skip)
                    .ExecuteUpdate(set =>
                        set.SetProperty(
                            d => d.NormalizedContentAttempts,
                            Document.MaxNormalizedContentAttempts
                        )
                    );
            }
        };
        var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        converter.Convert(Arg.Any<string>()).Returns(" ");

        var result = await Pass(clock: clock, converter: converter);

        result["Reports"].Should().Be(7);
        result["Eligible"].Should().Be(7);
        result["Starts"].Should().Be(6);
        result["Attempted"].Should().Be(5);
        result["Skipped"].Should().Be(1);
        result["Failed"].Should().Be(5);
        result["Deferred"].Should().Be(6);
        result["StopReason"].Should().Be("FailureLimit");
    }
}
