using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Integrations.Sec.Models;
using static Equibles.Holdings.HostedService.Services.Realtime13FIngestionService;

namespace Equibles.UnitTests.Holdings;

public class RecoveryTailWalkTests
{
    private static readonly EntryImport Stuck = new(EntryImportOutcome.Incomplete, true);
    private static readonly EntryImport Imported = new(EntryImportOutcome.Imported, false);

    [Fact]
    public async Task StuckPendingFiling_SkipsTheStoredTail_AndResolvesNothing()
    {
        var walk = new Walk(("stuck", Stuck), ("stored-1", Imported), ("stored-2", Imported));

        var result = await walk.Run(pending: ["stuck"], processed: ["stored-1", "stored-2"]);

        walk.Attempted.Should()
            .Equal(["stuck"], "nothing changed holdings, so the stored tail stays as it is");
        result.Skipped.Should().Be(2);
        result.Resolvable.Should().BeEmpty();
        result.Complete.Should().BeFalse();
        walk.Recorded.Should().BeEmpty();
    }

    [Fact]
    public async Task LaterPendingFilingThatImports_ReappliesItsTail_AndResolvesOnlyItself()
    {
        var walk = new Walk(
            ("stuck", Stuck),
            ("stored", Imported),
            ("new", Imported),
            ("stored-amendment", Imported)
        );

        var result = await walk.Run(
            pending: ["stuck", "new"],
            processed: ["stored", "stored-amendment"]
        );

        walk.Attempted.Should()
            .Equal(
                ["stuck", "new", "stored-amendment"],
                "the amendment after the change re-applies"
            );
        result.Resolvable.Should().Equal(["new"]);
        result.Complete.Should().BeFalse("the older stuck filing still anchors the next pass");
        walk.Recorded.Should().Equal(["new", "stored-amendment"]);
    }

    [Fact]
    public async Task PassAfterTheLaterFilingResolved_AttemptsOnlyTheStuckFiling()
    {
        var walk = new Walk(
            ("stuck", Stuck),
            ("stored", Imported),
            ("new", Imported),
            ("stored-amendment", Imported)
        );

        var result = await walk.Run(
            pending: ["stuck"],
            processed: ["stored", "new", "stored-amendment"]
        );

        walk.Attempted.Should().Equal(["stuck"]);
        result.Skipped.Should().Be(3);
    }

    [Fact]
    public async Task StuckFilingThatLaterImports_ReappliesEveryLaterFiling_AndCompletes()
    {
        var walk = new Walk(
            ("stuck", Imported),
            ("stored", Imported),
            ("stored-amendment", Imported)
        );

        var result = await walk.Run(pending: ["stuck"], processed: ["stored", "stored-amendment"]);

        walk.Attempted.Should().Equal(["stuck", "stored", "stored-amendment"]);
        result.Complete.Should().BeTrue();
        result.Resolvable.Should().Equal(["stuck"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureThatMayHaveWritten_ReappliesEveryLaterFiling(bool failed)
    {
        var outcome = failed ? EntryImportOutcome.Failed : EntryImportOutcome.Incomplete;
        var walk = new Walk(("partial", new EntryImport(outcome, false)), ("stored", Imported));

        var result = await walk.Run(pending: ["partial"], processed: ["stored"]);

        walk.Attempted.Should().Equal(["partial", "stored"], "a possible write reorders the book");
        result.Resolvable.Should().BeEmpty();
        result.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task UnreadableSource_DoesNotStartTheReplay()
    {
        var walk = new Walk(
            ("unreadable", new EntryImport(EntryImportOutcome.Failed, true)),
            ("stored", Imported)
        );

        await walk.Run(pending: ["unreadable"], processed: ["stored"]);

        walk.Attempted.Should().Equal(["unreadable"]);
    }

    [Fact]
    public async Task NeverProcessedFiling_AlwaysImports_AndReappliesItsTail()
    {
        var walk = new Walk(("stuck", Stuck), ("missing", Imported), ("stored", Imported));

        var result = await walk.Run(pending: ["stuck"], processed: ["stored"]);

        walk.Attempted.Should().Equal(["stuck", "missing", "stored"]);
        result.Resolvable.Should().BeEmpty("the missing filing was never pending");
    }

    [Fact]
    public async Task EveryAttemptImported_IsComplete_AndResolvesEveryPendingFiling()
    {
        var walk = new Walk(("first", Imported), ("stored", Imported), ("second", Imported));

        var result = await walk.Run(pending: ["first", "second"], processed: ["stored"]);

        walk.Attempted.Should().Equal(["first", "stored", "second"]);
        result.Complete.Should().BeTrue();
        result.Resolvable.Should().Equal(["first", "second"]);
        result.Imported.Should().Be(3);
    }

    [Fact]
    public async Task PendingFilingFollowedByAFailure_IsNotResolved()
    {
        var walk = new Walk(
            ("first", Imported),
            ("broken", new EntryImport(EntryImportOutcome.Failed, false))
        );

        var result = await walk.Run(pending: ["first"], processed: ["broken"]);

        result.Resolvable.Should().BeEmpty("a later filing in its tail did not import");
        result.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task InterruptedWalk_MarksNothing_SoTheNextWalkReimportsTheWriter()
    {
        var walk = new Walk(
            ("stuck", Stuck),
            ("unmarked", Imported),
            ("stored-amendment", Imported)
        );
        walk.CancelAt = "stored-amendment";

        var run = () => walk.Run(pending: ["stuck"], processed: ["stored-amendment"]);

        await run.Should().ThrowAsync<OperationCanceledException>();
        walk.Attempted.Should().Equal(["stuck", "unmarked", "stored-amendment"]);
        walk.Recorded.Should()
            .BeEmpty(
                "a marked writer would be skipped while the amendment behind it stays unapplied"
            );
    }

    [Fact]
    public async Task APendingFilingClosedWithoutRows_ReportsItsSourceProof()
    {
        var walk = new Walk(
            (
                "withheld",
                new EntryImport(
                    EntryImportOutcome.Imported,
                    true,
                    HoldingsImportFailureReason.ConfidentialTreatment
                )
            ),
            ("written", Imported),
            (
                "placeholder",
                new EntryImport(
                    EntryImportOutcome.Imported,
                    true,
                    HoldingsImportFailureReason.NoTrackedPositions
                )
            )
        );

        var result = await walk.Run(pending: ["withheld", "written", "placeholder"], processed: []);

        result.Resolvable.Should().Equal(["withheld", "written", "placeholder"]);
        result
            .ClosedWithoutRows.Should()
            .BeEquivalentTo(
                new Dictionary<string, HoldingsImportFailureReason>
                {
                    ["withheld"] = HoldingsImportFailureReason.ConfidentialTreatment,
                    ["placeholder"] = HoldingsImportFailureReason.NoTrackedPositions,
                },
                "a filing that wrote its rows keeps no closure, so its row keeps its failure reason"
            );
    }

    [Fact]
    public async Task AClosureBehindALaterFailure_IsNotReported()
    {
        var walk = new Walk(
            (
                "placeholder",
                new EntryImport(
                    EntryImportOutcome.Imported,
                    true,
                    HoldingsImportFailureReason.NoTrackedPositions
                )
            ),
            ("broken", new EntryImport(EntryImportOutcome.Failed, false))
        );

        var result = await walk.Run(pending: ["placeholder", "broken"], processed: []);

        result.Resolvable.Should().BeEmpty();
        result.ClosedWithoutRows.Should().BeEmpty("nothing closes while its later tail failed");
    }

    [Fact]
    public async Task SameBookIsReapplied_WhileUnrelatedBooksAreSkipped()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var walk = new DatedWalk(
            ("q1-orig", q1, ImportedFor(q1)),
            ("q2-stored", q2, ImportedFor(q2)),
            ("q1-amend", q1, ImportedFor(q1)),
            ("q3-stored", q3, ImportedFor(q3))
        );

        var result = await walk.Run(
            pending: ["q1-orig"],
            processed: ["q2-stored", "q1-amend", "q3-stored"]
        );

        walk.Attempted.Should().Equal(["q1-orig", "q1-amend"]);
        result.Skipped.Should().Be(2);
        result.Resolvable.Should().Equal(["q1-orig"]);
        result.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task VacatedDate_DirtiesTheVacatedBook_WhileOtherBooksStaySkipped()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var walk = new DatedWalk(
            ("moved-to-q2", q2, ImportedFor(q2, q1)),
            ("q1-amend", q1, ImportedFor(q1)),
            ("q3-stored", q3, ImportedFor(q3))
        );

        var result = await walk.Run(pending: ["moved-to-q2"], processed: ["q1-amend", "q3-stored"]);

        walk.Attempted.Should().Equal(["moved-to-q2", "q1-amend"]);
        result.Skipped.Should().Be(1);
        result.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task UnknownDateEntry_FailsSafeAndRunsWhenAnyBookIsDirty()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q3 = new DateOnly(2026, 9, 30);
        var walk = new DatedWalk(
            ("q1-orig", q1, ImportedFor(q1)),
            ("undated-stored", null, ImportedFor(q3)),
            ("q3-stored", q3, ImportedFor(q3))
        );

        var result = await walk.Run(
            pending: ["q1-orig"],
            processed: ["undated-stored", "q3-stored"]
        );

        walk.Attempted.Should()
            .Equal(
                ["q1-orig", "undated-stored", "q3-stored"],
                "undated-stored runs fail-safe and its write then dirties q3"
            );
        result.Skipped.Should().Be(0);
    }

    [Fact]
    public async Task UnknownDateEntry_SkipsOtherKnownBookWhenUndatedEntryTouchesNothing()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q3 = new DateOnly(2026, 9, 30);
        var walk = new DatedWalk(
            ("q1-orig", q1, ImportedFor(q1)),
            ("undated-stored", null, new EntryImport(EntryImportOutcome.Imported, true)),
            ("q3-stored", q3, ImportedFor(q3))
        );

        var result = await walk.Run(
            pending: ["q1-orig"],
            processed: ["undated-stored", "q3-stored"]
        );

        walk.Attempted.Should().Equal(["q1-orig", "undated-stored"]);
        result.Skipped.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonSettledAttemptThatMayHaveWritten_ReplaysEveryLaterBook(bool failed)
    {
        var outcome = failed ? EntryImportOutcome.Failed : EntryImportOutcome.Incomplete;
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var walk = new DatedWalk(
            ("partial-q1", q1, new EntryImport(outcome, false, AffectedDates: [q1])),
            ("q2-stored", q2, ImportedFor(q2)),
            ("q3-stored", q3, ImportedFor(q3))
        );

        var result = await walk.Run(pending: ["partial-q1"], processed: ["q2-stored", "q3-stored"]);

        walk.Attempted.Should().Equal(["partial-q1", "q2-stored", "q3-stored"]);
        result.Skipped.Should().Be(0);
        result.Resolvable.Should().BeEmpty();
        result.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task NewlyStoredPendingQuarter_DirtiesImmediateNeighbourWithoutCascading()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var walk = new DatedWalk(
            ("q1-new", q1, ImportedFor(q1)),
            ("q2-stored", q2, ImportedFor(q2)),
            ("q3-stored", q3, ImportedFor(q3))
        );

        var result = await walk.Run(
            pending: ["q1-new"],
            processed: ["q2-stored", "q3-stored"],
            unstoredBeforeWalk: ["q1-new"]
        );

        walk.Attempted.Should()
            .Equal(
                ["q1-new", "q2-stored"],
                "q2 sits within NeighbourWindowDays of newly stored q1, while q3 must not cascade"
            );
        result.Skipped.Should().Be(1);
        result.Resolvable.Should().Equal(["q1-new"]);
        result.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task AlreadyStoredPendingQuarter_DoesNotDirtyNextQuarter()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var walk = new DatedWalk(
            ("q1-replay", q1, ImportedFor(q1)),
            ("q2-stored", q2, ImportedFor(q2))
        );

        var result = await walk.Run(
            pending: ["q1-replay"],
            processed: ["q2-stored"],
            unstoredBeforeWalk: []
        );

        walk.Attempted.Should().Equal(["q1-replay"]);
        result.Skipped.Should().Be(1);
    }

    [Fact]
    public async Task PerBookResolution_ResolvesUnrelatedBook_WhileBlockingSameBookAndUndatedFailures()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var walk = new DatedWalk(
            ("q1-ok", q1, ImportedFor(q1)),
            ("q2-ok", q2, ImportedFor(q2)),
            ("q2-broken", q2, new EntryImport(EntryImportOutcome.Failed, true, AffectedDates: [q2]))
        );

        var result = await walk.Run(pending: ["q1-ok", "q2-ok", "q2-broken"], processed: []);

        result.Resolvable.Should().Equal(["q1-ok"]);
        result.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task PerBookResolution_UndatedLaterFailureBlocksEveryEarlierBook()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var walk = new DatedWalk(
            ("q1-ok", q1, ImportedFor(q1)),
            ("undated-broken", null, new EntryImport(EntryImportOutcome.Failed, true))
        );

        var result = await walk.Run(pending: ["q1-ok", "undated-broken"], processed: []);

        result.Resolvable.Should().BeEmpty();
        result.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task SkippedOutsideHistoryWindow_SettlesUnblocksEarlierRows_AndKeepsImportedCountAccurate()
    {
        var old = new DateOnly(2019, 12, 31);
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var walk = new DatedWalk(
            ("q1-ok", q1, ImportedFor(q1)),
            (
                "old-skipped",
                old,
                new EntryImport(
                    EntryImportOutcome.Skipped,
                    true,
                    HoldingsImportFailureReason.OutsideHistoryWindow,
                    [old]
                )
            ),
            ("q2-stored", q2, ImportedFor(q2))
        );

        var result = await walk.Run(pending: ["q1-ok", "old-skipped"], processed: ["q2-stored"]);

        walk.Attempted.Should().Equal(["q1-ok", "old-skipped"]);
        walk.Recorded.Should().Equal(["q1-ok", "old-skipped"]);
        result.Skipped.Should().Be(1);
        result.Imported.Should().Be(1, "Skipped rows settle without inflating the Imported count");
        result.Complete.Should().BeTrue();
        result.Resolvable.Should().Equal(["q1-ok", "old-skipped"]);
        result
            .ClosedWithoutRows.Should()
            .BeEquivalentTo(
                new Dictionary<string, HoldingsImportFailureReason>
                {
                    ["old-skipped"] = HoldingsImportFailureReason.OutsideHistoryWindow,
                }
            );
    }

    [Fact]
    public async Task ConfirmedZeroPositionOriginal_DoesNotDirtyNeighbourQuarter()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var walk = new DatedWalk(
            ("q1-zero-orig", q1, ZeroPositionOriginalFor(q1)),
            ("q2-stored", q2, ImportedFor(q2))
        );

        var result = await walk.Run(
            pending: ["q1-zero-orig"],
            processed: ["q2-stored"],
            unstoredBeforeWalk: ["q1-zero-orig"]
        );

        walk.Attempted.Should()
            .Equal(
                ["q1-zero-orig"],
                "a confirmed zero-position original wrote no positions and cannot supply a split-basis neighbour"
            );
        result.Skipped.Should().Be(1);
        result.Resolvable.Should().Equal(["q1-zero-orig"]);
        result.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task InterruptedWalkAfterQ2OriginalOverwritesQ2Amendment_PersistsQ2AmendmentForResume()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var persistedBeforeQ2Orig = new List<string>();
        var walk = new DatedWalk(
            ("q1-new", q1, ImportedFor(q1)),
            ("q2-orig", q2, ImportedFor(q2)),
            ("q2-amend", q2, ImportedFor(q2)),
            ("q3-stored", q3, ImportedFor(q3))
        )
        {
            CancelAt = "q2-amend",
        };
        walk.OnBeforeImport = acc =>
        {
            if (acc == "q2-orig")
                persistedBeforeQ2Orig.AddRange(walk.EnqueuedReplays);
        };

        var run = () =>
            walk.Run(
                pending: ["q1-new"],
                processed: ["q2-orig", "q2-amend", "q3-stored"],
                unstoredBeforeWalk: ["q1-new"],
                trackEnqueue: true
            );

        await run.Should().ThrowAsync<OperationCanceledException>();
        persistedBeforeQ2Orig
            .Should()
            .Contain("q2-amend", "q2-amend must be durably persisted before q2-orig overwrites it");
        walk.EnqueuedReplays.Should().NotContain("q3-stored");

        // On resume, q1-new is already stored (no longer in unstoredBeforeWalk), yet q2-amend
        // runs because it was persisted as a pending replay obligation before the interruption.
        var resumed = new DatedWalk(
            ("q1-new", q1, ImportedFor(q1)),
            ("q2-orig", q2, ImportedFor(q2)),
            ("q2-amend", q2, ImportedFor(q2)),
            ("q3-stored", q3, ImportedFor(q3))
        );
        var resumedResult = await resumed.Run(
            pending: ["q1-new", .. walk.EnqueuedReplays],
            processed: ["q2-orig", "q2-amend", "q3-stored"],
            unstoredBeforeWalk: [],
            trackEnqueue: true
        );

        resumed.Attempted.Should().Equal(["q1-new", "q2-orig", "q2-amend"]);
        resumedResult.Skipped.Should().Be(1);
        resumedResult.Complete.Should().BeTrue();
        resumedResult.Resolvable.Should().Contain(["q1-new", "q2-orig", "q2-amend"]);
    }

    [Fact]
    public async Task InterruptedWalkAtVacatedDateFiling_PersistsVacatedBookLaterFilingsBeforeImport()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var q3 = new DateOnly(2026, 9, 30);
        var persistedBeforeMove = new List<string>();
        var walk = new DatedWalk(
            ("moved-to-q2", q2, ImportedFor(q2, q1)),
            ("q1-amend", q1, ImportedFor(q1)),
            ("q3-stored", q3, ImportedFor(q3))
        )
        {
            CancelAt = "moved-to-q2",
        };
        walk.OnBeforeImport = acc =>
        {
            if (acc == "moved-to-q2")
                persistedBeforeMove.AddRange(walk.EnqueuedReplays);
        };
        var storedDates = new Dictionary<string, IReadOnlySet<DateOnly>>(
            StringComparer.OrdinalIgnoreCase
        )
        {
            ["moved-to-q2"] = new HashSet<DateOnly> { q1 },
        };

        var run = () =>
            walk.Run(
                pending: ["moved-to-q2"],
                processed: ["q1-amend", "q3-stored"],
                storedDates: storedDates,
                trackEnqueue: true
            );

        await run.Should().ThrowAsync<OperationCanceledException>();
        persistedBeforeMove
            .Should()
            .Equal(
                ["q1-amend"],
                "later processed filings on the vacated book must be persisted before import can delete old rows"
            );
    }

    [Fact]
    public async Task ProvisionalUntrackedIntermediate_SettlesAfterLaterVerifiedRestatementClearsTheBook()
    {
        var quarter = new DateOnly(2026, 6, 30);
        var walk = new DatedWalk(
            ("original", quarter, ImportedFor(quarter)),
            ("placeholder", quarter, ProvisionalFor(quarter)),
            ("addition", quarter, UntrackedAdditionFor(quarter)),
            ("restatement", quarter, VerifiedRestatementFor(quarter)),
            ("later-addition", quarter, ImportedFor(quarter))
        );

        var result = await walk.Run(
            pending: ["original", "placeholder"],
            processed: [],
            earlierBookCleared: true
        );

        walk.Attempted.Should()
            .Equal(["original", "placeholder", "addition", "restatement", "later-addition"]);
        result.Complete.Should().BeTrue();
        result.Resolvable.Should().Equal(["original", "placeholder"]);
        result
            .ClosedWithoutRows.Should()
            .Contain("placeholder", HoldingsImportFailureReason.SupersededByRestatement);
        walk.Recorded.Should().Contain("placeholder");
    }

    [Theory]
    [InlineData("restatement-failed")]
    [InlineData("no-restatement")]
    [InlineData("later-addition-failed")]
    [InlineData("book-still-held")]
    [InlineData("other-quarter-failed")]
    public async Task ProvisionalUntrackedIntermediate_StaysUnresolvedWhenTheLaterTailDoesNotClear(
        string shape
    )
    {
        var quarter = new DateOnly(2026, 6, 30);
        var restatement =
            shape == "restatement-failed"
                ? new EntryImport(EntryImportOutcome.Failed, true, AffectedDates: [quarter])
                : VerifiedRestatementFor(quarter);
        var laterPeriod = shape == "other-quarter-failed" ? new DateOnly(2026, 9, 30) : quarter;
        var laterAddition = shape is "later-addition-failed" or "other-quarter-failed"
            ? new EntryImport(EntryImportOutcome.Failed, true, AffectedDates: [laterPeriod])
            : ImportedFor(laterPeriod);
        var walk =
            shape == "no-restatement"
                ? new DatedWalk(
                    ("original", quarter, ImportedFor(quarter)),
                    ("placeholder", quarter, ProvisionalFor(quarter)),
                    ("addition", quarter, UntrackedAdditionFor(quarter))
                )
                : new DatedWalk(
                    ("original", quarter, ImportedFor(quarter)),
                    ("placeholder", quarter, ProvisionalFor(quarter)),
                    ("addition", quarter, UntrackedAdditionFor(quarter)),
                    ("restatement", quarter, restatement),
                    ("later-addition", laterPeriod, laterAddition)
                );

        var result = await walk.Run(
            pending: ["original", "placeholder"],
            processed: [],
            earlierBookCleared: shape != "book-still-held"
        );

        result.Complete.Should().BeFalse();
        result.Resolvable.Should().BeEmpty();
        result.ClosedWithoutRows.Should().NotContainKey("placeholder");
        walk.Recorded.Should().NotContain("placeholder");
    }

    [Fact]
    public async Task RestatementVacatingAnEarlierQuarter_CannotSupersedeThatQuartersPlaceholder()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var walk = new DatedWalk(
            ("original", q1, ImportedFor(q1)),
            ("placeholder", q1, ProvisionalFor(q1)),
            ("restatement", q2, VerifiedRestatementFor(q2) with { AffectedDates = [q2, q1] })
        );

        var result = await walk.Run(
            pending: ["original", "placeholder"],
            processed: [],
            storedDates: new Dictionary<string, IReadOnlySet<DateOnly>>
            {
                ["restatement"] = new HashSet<DateOnly> { q1 },
            },
            earlierBookCleared: true
        );

        result.Complete.Should().BeFalse();
        result.Resolvable.Should().BeEmpty();
        result.ClosedWithoutRows.Should().NotContainKey("placeholder");
        walk.Recorded.Should().NotContain("placeholder");
    }

    [Fact]
    public async Task InterruptedWalk_LeavesAProvisionalIntermediateUnsettled()
    {
        var quarter = new DateOnly(2026, 6, 30);
        var walk = new DatedWalk(
            ("original", quarter, ImportedFor(quarter)),
            ("placeholder", quarter, ProvisionalFor(quarter)),
            ("restatement", quarter, VerifiedRestatementFor(quarter))
        )
        {
            CancelAt = "restatement",
        };

        var run = () =>
            walk.Run(pending: ["original", "placeholder"], processed: [], earlierBookCleared: true);

        await run.Should().ThrowAsync<OperationCanceledException>();
        walk.Recorded.Should().BeEmpty();
    }

    [Fact]
    public async Task UninterruptedWalkWithEnqueuedReplay_ReportsEnqueuedResolvableSeparatelyFromOriginalPending()
    {
        var q1 = new DateOnly(2026, 3, 31);
        var q2 = new DateOnly(2026, 6, 30);
        var walk = new DatedWalk(
            ("q1-new", q1, ImportedFor(q1)),
            ("q2-orig", q2, ImportedFor(q2)),
            ("q2-amend", q2, ImportedFor(q2))
        );

        var result = await walk.Run(
            pending: ["q1-new"],
            processed: ["q2-orig", "q2-amend"],
            unstoredBeforeWalk: ["q1-new"],
            trackEnqueue: true
        );

        result.Complete.Should().BeTrue();
        result.Resolvable.Should().Equal(["q1-new"]);
        result.EnqueuedResolvable.Keys.Should().BeEquivalentTo(["q2-orig", "q2-amend"]);
    }

    private static EntryImport ImportedFor(params DateOnly[] affectedDates) =>
        new(
            EntryImportOutcome.Imported,
            false,
            AffectedDates: affectedDates,
            StoredPositions: true
        );

    private static EntryImport ZeroPositionOriginalFor(DateOnly reportDate) =>
        new(
            EntryImportOutcome.Imported,
            false,
            HoldingsImportFailureReason.NoTrackedPositions,
            [reportDate],
            StoredPositions: false
        );

    private static EntryImport ProvisionalFor(DateOnly reportDate) =>
        new(
            EntryImportOutcome.Incomplete,
            true,
            AffectedDates: [reportDate],
            ProvisionalUntracked: (reportDate, DateTime.UnixEpoch)
        );

    private static EntryImport UntrackedAdditionFor(DateOnly reportDate) =>
        new(
            EntryImportOutcome.Imported,
            true,
            HoldingsImportFailureReason.NoTrackedPositions,
            [reportDate]
        );

    private static EntryImport VerifiedRestatementFor(DateOnly reportDate) =>
        new(
            EntryImportOutcome.Imported,
            false,
            AffectedDates: [reportDate],
            VerifiedRestatementPeriod: reportDate
        );

    private sealed class DatedWalk(
        params (string Accession, DateOnly? ReportDate, EntryImport Result)[] steps
    )
    {
        public List<string> Attempted { get; } = [];
        public List<string> Recorded { get; } = [];
        public List<string> EnqueuedReplays { get; } = [];
        public string CancelAt { get; set; }
        public Action<string> OnBeforeImport { get; set; }

        public Task<RecoveryReplayResult> Run(
            string[] pending,
            string[] processed,
            IReadOnlyDictionary<string, IReadOnlySet<DateOnly>> storedDates = null,
            string[] unstoredBeforeWalk = null,
            bool trackEnqueue = false,
            bool? earlierBookCleared = null
        )
        {
            var entries = steps
                .Select(
                    (step, index) =>
                        new EdgarDailyIndexEntry
                        {
                            Cik = "1",
                            AccessionNumber = step.Accession,
                            DateFiled = new DateOnly(2026, 1, 1).AddDays(index),
                            ReportDate = step.ReportDate,
                            FormType = "13F-HR",
                        }
                )
                .ToList();
            var results = steps.ToDictionary(step => step.Accession, step => step.Result);
            return WalkRecoveryTail(
                entries,
                pending.ToHashSet(StringComparer.OrdinalIgnoreCase),
                processed.ToHashSet(StringComparer.OrdinalIgnoreCase),
                entry =>
                {
                    OnBeforeImport?.Invoke(entry.AccessionNumber);
                    Attempted.Add(entry.AccessionNumber);
                    if (entry.AccessionNumber == CancelAt)
                        throw new OperationCanceledException();
                    return Task.FromResult(results[entry.AccessionNumber]);
                },
                accessions =>
                {
                    Recorded.AddRange(accessions);
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                storedDates,
                unstoredBeforeWalk?.ToHashSet(StringComparer.OrdinalIgnoreCase),
                trackEnqueue
                    ? toPersist =>
                    {
                        EnqueuedReplays.AddRange(toPersist.Select(e => e.AccessionNumber));
                        return Task.CompletedTask;
                    }
                    : null,
                earlierBookCleared is { } cleared ? (_, _, _, _) => Task.FromResult(cleared) : null
            );
        }
    }

    private sealed class Walk(params (string Accession, EntryImport Result)[] steps)
    {
        public List<string> Attempted { get; } = [];
        public List<string> Recorded { get; } = [];
        public string CancelAt { get; set; }

        // The callers build both sets case-insensitively, as the ledger does.
        public Task<RecoveryReplayResult> Run(string[] pending, string[] processed)
        {
            var entries = steps
                .Select(
                    (step, index) =>
                        new EdgarDailyIndexEntry
                        {
                            Cik = "1",
                            AccessionNumber = step.Accession,
                            DateFiled = new DateOnly(2026, 1, 1).AddDays(index),
                            FormType = "13F-HR",
                        }
                )
                .ToList();
            var results = steps.ToDictionary(step => step.Accession, step => step.Result);
            return WalkRecoveryTail(
                entries,
                pending.ToHashSet(StringComparer.OrdinalIgnoreCase),
                processed.ToHashSet(StringComparer.OrdinalIgnoreCase),
                entry =>
                {
                    Attempted.Add(entry.AccessionNumber);
                    if (entry.AccessionNumber == CancelAt)
                        throw new OperationCanceledException();
                    return Task.FromResult(results[entry.AccessionNumber]);
                },
                accessions =>
                {
                    Recorded.AddRange(accessions);
                    return Task.CompletedTask;
                },
                CancellationToken.None
            );
        }
    }
}
