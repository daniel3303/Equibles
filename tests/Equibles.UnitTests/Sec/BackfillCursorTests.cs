using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

public class BackfillCursorTests
{
    private static readonly DateTime Now = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Floor_NewCursor_IsNull()
    {
        var cursor = new BackfillCursor("test");

        cursor.Floor.Should().BeNull();
        cursor.IsHydrated.Should().BeFalse();
        cursor.LastFullRescanAt.Should().BeNull();
    }

    [Fact]
    public void Advance_SetsFloorToBatchFrontier()
    {
        var cursor = new BackfillCursor("test");
        var frontier = new DateTime(2026, 7, 3, 12, 0, 0, DateTimeKind.Utc);

        cursor.Advance(frontier);

        cursor.Floor.Should().Be(frontier);
    }

    [Fact]
    public void Hydrate_SeedsFloorAndFullRescanStamp()
    {
        var cursor = new BackfillCursor("test");
        var floor = Now.AddDays(-2);
        var lastFullRescan = Now.AddHours(-3);

        cursor.Hydrate(floor, lastFullRescan);

        cursor.IsHydrated.Should().BeTrue();
        cursor.Floor.Should().Be(floor);
        cursor.LastFullRescanAt.Should().Be(lastFullRescan);
    }

    [Fact]
    public void Hydrate_SecondCall_IsIgnored()
    {
        // The manager hydrates on first use per process; a later stale re-read must never
        // regress live cursor state (an advanced floor, a fresh rescan stamp).
        var cursor = new BackfillCursor("test");
        cursor.Hydrate(Now.AddDays(-2), Now.AddHours(-3));
        cursor.Advance(Now.AddDays(-1));

        cursor.Hydrate(Now.AddDays(-30), null);

        cursor.Floor.Should().Be(Now.AddDays(-1));
        cursor.LastFullRescanAt.Should().Be(Now.AddHours(-3));
    }

    [Fact]
    public void TryStartFullRescan_FirstWalkSeedsFloorEvenWithALegacyStamp()
    {
        var cursor = new BackfillCursor("test");
        cursor.Hydrate(null, Now.AddHours(-2));

        cursor.TryStartFullRescan(Now).Should().BeTrue();
        cursor.Floor.Should().Be(Now - BackfillCursor.BoundedRescanCommitMargin);
        cursor.LastFullRescanAt.Should().Be(Now.AddHours(-2));
    }

    [Fact]
    public void TryStartFullRescan_IntervalRunsFromCompletionAndKeepsTheFrontier()
    {
        var cursor = new BackfillCursor("test");
        cursor.Hydrate(Now.AddDays(-2), Now.AddDays(-1));
        cursor.TryStartFullRescan(Now).Should().BeTrue();
        cursor.AdvanceRange(Guid.NewGuid(), 12);
        cursor.LastFullRescanAt.Should().Be(Now.AddDays(-1));

        cursor.CompleteFullRescan(Now.AddHours(2));
        cursor.TryStartFullRescan(Now.AddDays(1)).Should().BeFalse();
        cursor.TryStartFullRescan(Now.AddHours(26)).Should().BeTrue();
        cursor.After.Should().BeNull();
        cursor.Floor.Should().Be(Now.AddDays(-2));
        cursor.LastFullRescanAt.Should().Be(Now.AddHours(2));
    }

    [Fact]
    public void PauseAfterFailure_OnlyRetriesTheSamePositionOnce()
    {
        var cursor = new BackfillCursor("test");
        cursor.TryStartFullRescan(Now);
        var position = Guid.NewGuid();
        cursor.AdvanceRange(position, 1);

        cursor.PauseAfterFailure(Now).Should().BeTrue();
        cursor.TryStartFullRescan(Now.AddMinutes(29)).Should().BeFalse();
        cursor.TryStartFullRescan(Now.AddMinutes(30)).Should().BeTrue();
        cursor.After.Should().Be(position);
        cursor.PauseAfterFailure(Now.AddMinutes(30)).Should().BeFalse();
        cursor.AdvanceRange(Guid.NewGuid(), 1);
        cursor.TryStartFullRescan(Now.AddMinutes(30)).Should().BeTrue();
        cursor.PauseAfterFailure(Now.AddMinutes(30)).Should().BeTrue();
    }

    [Fact]
    public void TryStartBoundedRescan_NoFloor_IsRefused()
    {
        // A floorless cursor has never processed anything — there is no frontier to look
        // behind, so only the id walk applies.
        var cursor = new BackfillCursor("test");

        cursor.TryStartBoundedRescan(Now).Should().BeFalse();
    }

    [Fact]
    public void TryStartBoundedRescan_WithFloor_AllowsAndKeepsFloor()
    {
        var cursor = new BackfillCursor("test");
        var frontier = Now.AddDays(-1);
        cursor.Advance(frontier);

        var allowed = cursor.TryStartBoundedRescan(Now);

        allowed.Should().BeTrue();
        cursor.Floor.Should().Be(frontier);
    }

    [Fact]
    public void TryStartBoundedRescan_WithinInterval_IsRateLimited()
    {
        var cursor = new BackfillCursor("test");
        cursor.Advance(Now.AddDays(-1));
        Rescan(cursor, Now);

        cursor.TryStartBoundedRescan(Now.AddMinutes(59)).Should().BeFalse();
    }

    [Fact]
    public void TryStartBoundedRescan_AfterInterval_AllowsAgain()
    {
        var cursor = new BackfillCursor("test");
        cursor.Advance(Now.AddDays(-1));
        Rescan(cursor, Now);

        cursor.TryStartBoundedRescan(Now.AddMinutes(61)).Should().BeTrue();
    }

    [Fact]
    public void TryStartBoundedRescan_FirstInProcess_LooksBackTheWholeWindow()
    {
        // A fresh process cannot know which rows the previous one read, so its first rescan
        // covers the full lookback behind the floor.
        var cursor = new BackfillCursor("test");
        var frontier = Now.AddMinutes(-5);
        Read(cursor, Now.AddMinutes(-30), frontier);

        cursor.TryStartBoundedRescan(Now).Should().BeTrue();

        cursor.BoundedRescanFloor.Should().Be(frontier - BackfillCursor.BoundedRescanLookback);
    }

    [Fact]
    public void TryStartBoundedRescan_AfterFlooredBatches_StartsAtThePreviousRescansFloor()
    {
        // Floored batches read only rows at or above the floor, so after one rescan the next
        // only needs the rows from where that rescan's floor stood, less the commit margin.
        var cursor = new BackfillCursor("test");
        var frontier = Now.AddMinutes(-5);
        cursor.Advance(frontier);
        Rescan(cursor, Now);
        Read(cursor, frontier.AddMinutes(1), frontier.AddMinutes(20));
        Read(cursor, frontier.AddMinutes(20), frontier.AddMinutes(40));

        cursor.TryStartBoundedRescan(Now.AddMinutes(61)).Should().BeTrue();

        // A row stamped up to an hour before it commits can still land behind that floor.
        cursor.BoundedRescanFloor.Should().Be(frontier.AddHours(-1));
    }

    [Fact]
    public void TryStartBoundedRescan_AfterARescanBatch_StartsAtItsOldestRow()
    {
        // A rescan batch reads stragglers behind the floor; any it fails to process again stay
        // there, so the next rescan must reach back to the batch's oldest row.
        var cursor = new BackfillCursor("test");
        var frontier = Now.AddMinutes(-5);
        cursor.Advance(frontier);
        Rescan(cursor, Now);
        var straggler = frontier.AddHours(-3);
        Read(cursor, straggler, frontier.AddHours(-2));
        Read(cursor, frontier.AddHours(-2), frontier.AddMinutes(30));

        cursor.TryStartBoundedRescan(Now.AddMinutes(61)).Should().BeTrue();

        cursor.BoundedRescanFloor.Should().Be(straggler - BackfillCursor.BoundedRescanCommitMargin);
        cursor.Floor.Should().Be(frontier.AddMinutes(30));
    }

    [Fact]
    public void TryStartBoundedRescan_NeverLooksBackFurtherThanTheWindow()
    {
        // The frontier can advance by years between hourly scans.
        var cursor = new BackfillCursor("test");
        var frontier = Now.AddMinutes(-5);
        cursor.Advance(frontier);
        Rescan(cursor, Now);
        Read(cursor, Now.AddYears(-3), Now.AddYears(-2));
        Read(cursor, Now.AddYears(-2), frontier);

        cursor.TryStartBoundedRescan(Now.AddMinutes(61)).Should().BeTrue();

        cursor.BoundedRescanFloor.Should().Be(frontier - BackfillCursor.BoundedRescanLookback);
    }

    [Fact]
    public void TryStartBoundedRescan_QueryNeverCompleted_KeepsTheWindowDue()
    {
        // A rescan whose query faulted read nothing, so the next one must start from the same
        // floor rather than from where the frontier stood when it was admitted.
        var cursor = new BackfillCursor("test");
        var frontier = Now.AddMinutes(-5);
        cursor.Advance(frontier);
        Rescan(cursor, Now);
        var straggler = frontier.AddHours(-4);
        Read(cursor, straggler, frontier.AddMinutes(30));
        cursor.TryStartBoundedRescan(Now.AddMinutes(61)).Should().BeTrue();
        var failedFloor = cursor.BoundedRescanFloor;

        cursor.Advance(frontier.AddMinutes(60));

        cursor.TryStartBoundedRescan(Now.AddMinutes(122)).Should().BeTrue();
        cursor.BoundedRescanFloor.Should().Be(failedFloor);
        failedFloor.Should().Be(straggler.AddHours(-1));
    }

    [Fact]
    public void NoteRead_BatchThatFaults_KeepsItsRowsInTheNextWindow()
    {
        // The manager records a batch's oldest row before processing it, so a batch that throws
        // and never advances still leaves its rows inside the next rescan.
        var cursor = new BackfillCursor("test");
        var frontier = Now.AddMinutes(-5);
        cursor.Advance(frontier);
        Rescan(cursor, Now);
        var straggler = frontier.AddHours(-4);

        cursor.NoteRead(straggler);

        cursor.TryStartBoundedRescan(Now.AddMinutes(61)).Should().BeTrue();
        cursor.BoundedRescanFloor.Should().Be(straggler.AddHours(-1));
    }

    [Fact]
    public void TryStartBoundedRescan_RateLimited_KeepsThePendingWindow()
    {
        // A refused start must not consume the oldest row read, or the rescan after it would
        // skip the batches read in between.
        var cursor = new BackfillCursor("test");
        var frontier = Now.AddMinutes(-5);
        cursor.Advance(frontier);
        Rescan(cursor, Now);
        var straggler = frontier.AddHours(-2);
        Read(cursor, straggler, frontier);

        cursor.TryStartBoundedRescan(Now.AddMinutes(30)).Should().BeFalse();
        cursor.TryStartBoundedRescan(Now.AddMinutes(61)).Should().BeTrue();

        cursor.BoundedRescanFloor.Should().Be(straggler - BackfillCursor.BoundedRescanCommitMargin);
    }

    private static void Read(BackfillCursor cursor, DateTime first, DateTime last)
    {
        cursor.NoteRead(first);
        cursor.Advance(last);
    }

    private static void Rescan(BackfillCursor cursor, DateTime at)
    {
        cursor.TryStartBoundedRescan(at).Should().BeTrue();
        cursor.CompleteBoundedRescan();
    }
}
