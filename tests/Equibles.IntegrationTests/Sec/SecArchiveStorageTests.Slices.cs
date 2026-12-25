using System.Data.Common;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;
using static Equibles.Integrations.Sec.Models.SecArchiveCheckpoint;
using static Equibles.Sec.HostedService.Models.SecArchiveSliceResult;

namespace Equibles.IntegrationTests.Sec;

public partial class SecArchiveStorageTests
{
    private static readonly SecArchiveSliceRequest Slice = new("test", "1234567", Selection)
    {
        Options = new() { MaxDocuments = 10, MaxDecodedBytes = 100_000 },
    };

    // Names the selected CIK as the subject of another registrant's filing.
    private static readonly string AssociationBody = Submission()
        .Replace(
            $"<FILER>\n<CIK>{ArchiveCik}\n</FILER>",
            $"""
            <SUBJECT-COMPANY>
            <CONFORMED-NAME>SUBJECT INC
            <CIK>{ArchiveCik}
            <FILE-NUMBER>005-12345
            </SUBJECT-COMPANY>
            <FILED-BY>
            <CONFORMED-NAME>FILING LLC
            <CIK>{OtherCik}
            </FILED-BY>
            """
        );

    [Fact]
    public async Task RunSlice_CommitBeforeCheckpoint_RestartDoesNotDownloadAgain()
    {
        await SeedIssuer();
        CaptureSends();
        using var handler = new ArchiveHttp([new(First)]);
        // The process dies with the document committed: no later write to the progress row lands.
        await using (
            var crashing = Services(
                handler,
                new ProgressWriteFailure(() => handler.Documents.Count > 0)
            )
        )
        {
            var crash = () => RunSlice(crashing, Slice);
            await crash.Should().ThrowAsync<InvalidOperationException>();
        }
        (await DbContext.Set<Document>().CountAsync()).Should().Be(1);

        await using var provider = Services(handler);
        (await RunSlice(provider, Slice)).Status.Should().Be(SliceStatus.NotClaimed);

        await ExpireLease();
        var resumed = await RunSlice(provider, Slice);
        resumed.Phase.Should().Be(SecArchivePhase.AwaitingChunks);
        resumed.Storage.AwaitingChunksAccessions.Should().Equal(First);
        (await Progress()).LastVerifiedAt.Should().BeNull();
        handler.Documents.Should().Equal(First);

        // Once its text is chunked the selection is verified without asking SEC again.
        var requests = handler.ListingRequests;
        await ChunkEverything();
        await MakeDue();
        var verified = await RunSlice(provider, Slice);
        verified.Phase.Should().Be(SecArchivePhase.Verified);
        verified.NextAttemptAt.Should().BeNull();
        verified.Enumeration.Should().BeNull();
        handler.ListingRequests.Should().Be(requests);
        (await Progress()).LastVerifiedAt.Should().NotBeNull();
        (await RunSlice(provider, Slice)).Status.Should().Be(SliceStatus.NotClaimed);
    }

    [Fact]
    public async Task RunSlice_ExpiredLease_RejectsStaleCheckpointWriter()
    {
        await SeedIssuer();
        using var handler = new ArchiveHttp([new(First), new(Second)]);
        await using var stale = Services(handler);
        await using var current = Services(handler);
        SecArchiveSliceResult takeover = null;
        CaptureSends(async message =>
        {
            if (message.AccessionNumber != First || takeover != null)
                return;
            await ExpireLease();
            takeover = await RunSlice(current, Slice);
        });

        var overtaken = await RunSlice(stale, Slice);

        takeover.Phase.Should().Be(SecArchivePhase.AwaitingChunks);
        takeover.Storage.StoredAccessions.Should().Equal(First, Second);
        overtaken.Status.Should().Be(SliceStatus.LeaseLost);
        var progress = await Progress();
        progress.Phase.Should().Be(SecArchivePhase.AwaitingChunks);
        progress.LeaseToken.Should().BeNull();
        progress.VerifiedCount.Should().Be(2);
        handler.Documents.Should().Equal(First, Second);
    }

    [Fact]
    public async Task RunSlice_AssociationOnly_RecordsEvidenceAndReachesNextDocument()
    {
        await SeedIssuer();
        var sends = CaptureSends();
        using var handler = new ArchiveHttp([new(First, Body: AssociationBody), new(Second)]);
        await using var provider = Services(handler);

        var result = await RunSlice(provider, Slice);

        result.Storage.AssociationOnlyAccessions.Should().Equal(First);
        result.Storage.StoredAccessions.Should().Equal(Second);
        result.Storage.UnresolvedAccessions.Should().BeEmpty();
        var progress = await Progress();
        (progress.SelectedCount, progress.VerifiedCount, progress.AssociationOnlyCount)
            .Should()
            .Be((2, 1, 1));

        var parties = await DbContext
            .Set<SecSubmissionParty>()
            .Where(party => party.AccessionNumber == First)
            .OrderBy(party => party.BlockOrdinal)
            .ToListAsync();
        parties
            .Select(party => (party.Role, party.Cik, party.ConformedName, party.FileNumber))
            .Should()
            .Equal(
                (SecSubmissionPartyRole.SubjectCompany, "1234567", "SUBJECT INC", "005-12345"),
                (SecSubmissionPartyRole.FiledBy, "7654321", "FILING LLC", null)
            );
        parties.Should().OnlyContain(party => party.FilingDate == Filed && party.Form == "8-K");
        parties.Select(party => party.EvidenceDigest).Distinct().Should().ContainSingle();
        parties[0].HeaderSource.Should().EndWith($"/{First}.txt");

        (await DbContext.Set<Document>().SingleAsync()).AccessionNumber.Should().Be(Second);
        (await DbContext.Set<SecArchiveDocument>().SingleAsync())
            .AccessionNumber.Should()
            .Be(Second);
        (await DbContext.Set<Chunk>().AnyAsync()).Should().BeFalse();
        sends.Should().ContainSingle().Which.Message.AccessionNumber.Should().Be(Second);

        // The recorded evidence answers for the filing from now on.
        await RunSlice(provider, Slice with { Reopen = true });
        handler.Documents.Should().Equal(First, Second);
        (await DbContext.Set<SecSubmissionParty>().CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task RunSlice_ExistingOtherIssuer_PreservesOwnershipAndReportsGap()
    {
        await SeedIssuer();
        var owner = await SeedOtherIssuer();
        await SeedExisting(
            owner.Id,
            First,
            $"https://www.sec.gov/Archives/edgar/data/7654321/{First}.txt"
        );
        CaptureSends();
        using var handler = new ArchiveHttp([new(First), new(Second)]);
        await using var provider = Services(handler);

        var result = await RunSlice(provider, Slice);

        result.Phase.Should().Be(SecArchivePhase.EnumeratedWithGaps);
        result.Storage.StoredAccessions.Should().Equal(Second);
        result.Storage.UnresolvedAccessions.Should().Equal(First);
        (await Gaps()).Should().Equal((First, ResolutionReason.OwnershipConflict));
        var held = await DbContext
            .Set<Document>()
            .Include(d => d.Content.FileContent)
            .SingleAsync(d => d.AccessionNumber == First);
        held.EquityIssuerId.Should().Be(owner.Id);
        Encoding.UTF8.GetString(held.Content.FileContent.Bytes).Should().Be("Existing filing");
        (await DbContext.Set<SecArchiveDocument>().SingleAsync())
            .AccessionNumber.Should()
            .Be(Second);
        (
            await DbContext
                .Set<SecSubmissionParty>()
                .Where(p => p.AccessionNumber == First)
                .SingleAsync()
        )
            .Role.Should()
            .Be(SecSubmissionPartyRole.Filer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunSlice_UnreadableOrOversize_NeverReportsVerifiedCoverage(bool oversize)
    {
        await SeedIssuer();
        CaptureSends();
        var body = oversize
            ? Submission(new string('x', 200_000))
            : "<html>Not a submission</html>";
        using var handler = new ArchiveHttp([new(First, Body: body), new(Second)]);
        await using var provider = Services(handler);

        await RunSlice(provider, Slice);
        await ChunkEverything();
        await MakeDue();
        var result = await RunSlice(provider, Slice);

        result.Phase.Should().Be(SecArchivePhase.EnumeratedWithGaps);
        result.NextAttemptAt.Should().BeNull();
        result.Storage.StoredAccessions.Should().Equal(Second);
        result.Storage.UnresolvedAccessions.Should().Equal(First);
        var progress = await Progress();
        progress.LastVerifiedAt.Should().BeNull();
        progress.UnresolvedCount.Should().Be(1);
        (await Gaps())
            .Should()
            .Equal(
                (
                    First,
                    oversize
                        ? ResolutionReason.IdentityLengthOversize
                        : ResolutionReason.InvalidContent
                )
            );

        if (!oversize)
            return;
        var larger = Slice with
        {
            Reopen = true,
            Options = Slice.Options with { MaxDecodedBytes = 1_000_000 },
        };
        (await RunSlice(provider, larger)).Storage.UnresolvedAccessions.Should().BeEmpty();
        (await Gaps()).Should().BeEmpty();
    }

    [Fact]
    public async Task RunSlice_NotifyFailure_ReplaysSameDocumentIdentity()
    {
        await SeedIssuer();
        var lost = CaptureSends(_ => throw new InvalidOperationException("Simulated lost send"));
        using var handler = new ArchiveHttp([new(First)]);
        await using var provider = Services(handler);

        var first = await RunSlice(provider, Slice);
        first.Storage.StoredAccessions.Should().Equal(First);
        first.Notifications.Failed.Should().Be(1);
        first.NextAttemptAt.Should().NotBeNull();
        var requests = handler.ListingRequests;

        var recovered = CaptureSends();
        await MakeDue();
        var second = await RunSlice(provider, Slice);

        second.Notifications.Sent.Should().Be(1);
        var document = await DbContext.Set<Document>().SingleAsync();
        recovered.Should().ContainSingle().Which.MessageId.Should().Be(document.Id);
        lost.Should().OnlyContain(send => send.MessageId == document.Id);
        (await DbContext.Set<SecArchiveDocument>().SingleAsync()).SentAt.Should().NotBeNull();
        handler.Documents.Should().Equal(First);
        handler.ListingRequests.Should().Be(requests);
    }

    [Fact]
    public async Task RunSlice_DoesNotStampFullSyncOrChangeLiveRetries()
    {
        var issuer = await SeedIssuer();
        CaptureSends();
        using var handler = new ArchiveHttp([new(First), new(Second, Body: null)]);

        async Task<object[]> LiveState()
        {
            await using var fresh = Fixture.CreateDbContext();
            object[] rows =
            [
                .. await fresh.Set<EquityIssuer>().ToListAsync(),
                .. await fresh.Set<EquityListing>().ToListAsync(),
                .. await fresh.Set<CompanyFilingSyncState>().ToListAsync(),
                .. await fresh.Set<FailedFilingIngest>().ToListAsync(),
            ];
            return rows.Select(row => fresh.Entry(row).CurrentValues.Clone())
                .Select(values =>
                    (object)
                        string.Join(
                            "|",
                            values.Properties.Select(property =>
                                $"{property.Name}={values[property]}"
                            )
                        )
                )
                .ToArray();
        }

        var before = await LiveState();
        before.Should().Contain(row => ((string)row).Contains(issuer.Id.ToString()));
        await using var provider = Services(handler);
        var result = await RunSlice(provider, Slice);

        result.Phase.Should().Be(SecArchivePhase.EnumeratedWithGaps);
        result.Storage.StoredAccessions.Should().Equal(First);
        (await Gaps()).Should().Equal((Second, ResolutionReason.DocumentMissing));
        (await LiveState()).Should().Equal(before);
    }

    [Fact]
    public async Task RunSlice_FilerWithoutIssuer_KeepsEvidenceAndStoresOnceReopened()
    {
        CaptureSends();
        using var handler = new ArchiveHttp([new(First)]);
        await using var provider = Services(handler);

        var unknown = await RunSlice(provider, Slice);
        unknown.Phase.Should().Be(SecArchivePhase.EnumeratedWithGaps);
        (await Gaps()).Should().Equal((First, ResolutionReason.UnresolvedIssuer));
        (await DbContext.Set<SecSubmissionParty>().SingleAsync()).Cik.Should().Be("1234567");

        await SeedIssuer();
        (await RunSlice(provider, Slice)).Status.Should().Be(SliceStatus.NotClaimed);
        var reopened = await RunSlice(provider, Slice with { Reopen = true });
        reopened.Storage.StoredAccessions.Should().Equal(First);
        (await Progress()).UnresolvedCount.Should().Be(0);
    }

    [Fact]
    public async Task RunSlice_ChangedSelectionOrClaimedIssuer_LeavesTheRecordedProgress()
    {
        await SeedIssuer();
        CaptureSends();
        using var handler = new ArchiveHttp([new(First)]);
        await using var provider = Services(handler);
        await RunSlice(provider, Slice);
        var recorded = (await Progress()).Checkpoint;
        var requests = handler.ListingRequests;

        var changed = () =>
            RunSlice(
                provider,
                Slice with
                {
                    Reopen = true,
                    Selection = Selection with
                    {
                        RequiredItemsByForm = new Dictionary<string, IReadOnlyCollection<string>>
                        {
                            ["8-K"] = ["9.01"],
                        },
                    },
                }
            );
        await changed.Should().ThrowAsync<ArgumentException>();

        using (provider.GetRequiredService<ISecArchiveWorkSignal>().ClaimIssuer([ArchiveCik]))
        {
            (await RunSlice(provider, Slice with { Reopen = true }))
                .Status.Should()
                .Be(SliceStatus.Yielded);
        }

        handler.ListingRequests.Should().Be(requests);
        (await Progress()).Checkpoint.Should().Be(recorded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunSlice_FilingKnownByAssociation_SettlesWithoutVerified(bool besideHeld)
    {
        await SeedIssuer();
        CaptureSends();
        Filing[] rows = [new(First, Body: AssociationBody), new(Second)];
        using var handler = new ArchiveHttp(besideHeld ? rows : rows[..1]);
        await using var provider = Services(handler);

        await RunSlice(provider, Slice);
        await ChunkEverything();
        await MakeDue();
        var result = await RunSlice(provider, Slice);

        result.Phase.Should().Be(SecArchivePhase.EnumeratedWithGaps);
        result.NextAttemptAt.Should().BeNull();
        result.Storage.AssociationOnlyAccessions.Should().Equal(First);
        result.Storage.UnresolvedAccessions.Should().BeEmpty();
        var progress = await Progress();
        progress.LastVerifiedAt.Should().BeNull();
        (progress.AssociationOnlyCount, progress.UnresolvedCount).Should().Be((1, 0));
        progress.VerifiedCount.Should().Be(besideHeld ? 1 : 0);
    }

    [Fact]
    public async Task RunSlice_StoppedBetweenPartyInserts_StillFindsTheFilerNamedLast()
    {
        await SeedIssuer();
        CaptureSends();
        var body = Submission()
            .Replace(
                "<FILER>",
                $"<SUBJECT-COMPANY>\n<CIK>{ArchiveCik}\n</SUBJECT-COMPANY>\n<FILER>"
            );
        using var handler = new ArchiveHttp([new(First, Body: body)]);
        await using var provider = Services(handler, new SecondPartyInsertFailure());
        var request = Slice with
        {
            Options = Slice.Options with { Retry = new() { FirstDelay = TimeSpan.Zero } },
        };

        (await RunSlice(provider, request)).Phase.Should().Be(SecArchivePhase.RetryDue);
        (await Gaps()).Should().Equal((First, ResolutionReason.RetryableFailure));
        (await DbContext.Set<SecSubmissionParty>().AnyAsync()).Should().BeFalse();

        await MakeDue();
        var result = await RunSlice(provider, request);

        result.Storage.StoredAccessions.Should().Equal(First);
        result.Storage.AssociationOnlyAccessions.Should().BeEmpty();
        (
            await DbContext
                .Set<SecSubmissionParty>()
                .OrderBy(party => party.BlockOrdinal)
                .Select(party => party.Role)
                .ToListAsync()
        )
            .Should()
            .Equal(SecSubmissionPartyRole.SubjectCompany, SecSubmissionPartyRole.Filer);
    }

    [Fact]
    public async Task RunSlice_ProcessDiesInAReopenedSlice_AnotherWorkerFinishesTheListing()
    {
        await SeedIssuer();
        CaptureSends();
        using var handler = new ArchiveHttp([new(First)]);
        await using var provider = Services(handler);
        await RunSlice(provider, Slice);
        await ChunkEverything();
        await MakeDue();
        (await RunSlice(provider, Slice)).Phase.Should().Be(SecArchivePhase.Verified);
        var verifiedAt = (await Progress()).LastVerifiedAt;

        // It dies while the fresh listing is on its way: no later write to the progress row lands.
        var requests = handler.ListingRequests;
        await using (
            var dying = Services(
                handler,
                new ProgressWriteFailure(() => handler.ListingRequests > requests)
            )
        )
        {
            var death = () => RunSlice(dying, Slice with { Reopen = true });
            await death.Should().ThrowAsync<InvalidOperationException>();
        }
        var left = await Progress();
        left.Phase.Should().Be(SecArchivePhase.Enumerating);
        left.NextAttemptAt.Should().NotBeNull();

        await ExpireLease();
        var finished = await RunSlice(provider, Slice);

        finished.Enumeration.ListingRequests.Should().Be(1);
        finished.Phase.Should().Be(SecArchivePhase.Verified);
        (await Progress()).LastVerifiedAt.Should().BeAfter(verifiedAt.Value);
        handler.Documents.Should().Equal(First);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"Version\":0}")]
    [InlineData("{\"Version\":1,\"Checkpoint\":{\"HasFreshListing\":false}}")]
    public async Task RunSlice_SettledPhaseWithoutItsProof_ReadsTheListingAgain(string checkpoint)
    {
        await SeedIssuer();
        CaptureSends();
        using var handler = new ArchiveHttp([new(First)]);
        await using var provider = Services(handler);
        await RunSlice(provider, Slice);
        await ChunkEverything();
        await MakeDue();
        await RunSlice(provider, Slice);
        await DbContext
            .Set<SecArchiveProgress>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.Checkpoint, checkpoint)
                    .SetProperty(row => row.NextAttemptAt, PriorSync)
            );

        var result = await RunSlice(provider, Slice);

        result.Enumeration.Should().NotBeNull();
        result.Phase.Should().Be(SecArchivePhase.Verified);
        result.Storage.StoredAccessions.Should().Equal(First);
        handler.Documents.Should().Equal(First);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("7.01")]
    public async Task RunSlice_StoredItemsMissTheSelection_IsAGapUntilTheyAgree(string stored)
    {
        var issuer = await SeedIssuer();
        CaptureSends();
        await SeedExisting(
            issuer.Id,
            First,
            $"https://www.sec.gov/Archives/edgar/data/1234567/{First}.txt"
        );
        Task SetItems(string items) =>
            DbContext
                .Set<Document>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Items, items));
        await SetItems(stored);
        await ChunkEverything();
        using var handler = new ArchiveHttp([new(First)]);
        await using var provider = Services(handler);
        var request = Slice with
        {
            Selection = Selection with
            {
                RequiredItemsByForm = new Dictionary<string, IReadOnlyCollection<string>>
                {
                    ["8-K"] = ["2.02"],
                },
            },
        };

        var disagreeing = await RunSlice(provider, request);

        disagreeing.Phase.Should().Be(SecArchivePhase.EnumeratedWithGaps);
        disagreeing.NextAttemptAt.Should().NotBeNull();
        disagreeing.Storage.StoredAccessions.Should().BeEmpty();
        disagreeing.Storage.UnresolvedAccessions.Should().Equal(First);
        disagreeing.Storage.ItemsDisagreeAccessions.Should().Equal(First);
        (await Gaps()).Should().Equal((First, ResolutionReason.ItemsDisagree));
        handler.Documents.Should().BeEmpty();
        var kept = await DbContext
            .Set<Document>()
            .AsNoTracking()
            .Include(d => d.Content.FileContent)
            .SingleAsync();
        (kept.EquityIssuerId, kept.Items).Should().Be((issuer.Id, stored));
        Encoding.UTF8.GetString(kept.Content.FileContent.Bytes).Should().Be("Existing filing");

        var requests = handler.ListingRequests;
        await SetItems("2.02,9.01");
        await MakeDue();
        (await RunSlice(provider, request)).Phase.Should().Be(SecArchivePhase.Verified);
        (await Gaps()).Should().BeEmpty();
        handler.ListingRequests.Should().Be(requests);
    }

    [Fact]
    public async Task RunSlice_LiveWorkNeverLeavesRoom_ReturnsAndSaysWhetherTheSignalWasEverOpen()
    {
        using var handler = new ArchiveHttp([new(First)]);
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
        var request = Slice with { LongestPause = TimeSpan.FromMilliseconds(200) };
        Task<SecArchiveSliceResult> Run() =>
            storage.RunSlice(request).WaitAsync(TimeSpan.FromSeconds(20));

        (await Run()).Status.Should().Be(SliceStatus.NotInitialized);

        var signal = provider.GetRequiredService<ISecArchiveWorkSignal>();
        signal.CompleteInitialFreshPass();
        using (signal.EnterFreshWork())
            (await Run()).Status.Should().Be(SliceStatus.Yielded);
        handler.ListingRequests.Should().Be(0);
        (await DbContext.Set<SecArchiveProgress>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task RunSlice_HostStopsWithoutTheCallersToken_FreesTheClaimAndRecordsNoFailure()
    {
        await SeedIssuer();
        CaptureSends();
        using var stopping = new CancellationTokenSource();
        var host = Substitute.For<IHostApplicationLifetime>();
        host.ApplicationStopping.Returns(stopping.Token);
        using var handler = new ArchiveHttp([new(First)]) { OnListing = stopping.Cancel };
        await using var provider = Services(
            handler,
            configure: services => services.AddSingleton(host)
        );

        var stopped = () => RunSlice(provider, Slice);
        await stopped.Should().ThrowAsync<OperationCanceledException>();

        var progress = await Progress();
        progress.ConsecutiveFailures.Should().Be(0);
        progress.Phase.Should().Be(SecArchivePhase.Enumerating);
        progress.LeaseToken.Should().BeNull();
        progress.NextAttemptAt.Should().BeOnOrBefore(DateTime.UtcNow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunSlice_FirstNotificationStaysPending_ReachesTheNextAndComesBack(bool locked)
    {
        await SeedIssuer();
        HashSet<string> failing = [First, Second];
        var sends = CaptureSends(message =>
            failing.Contains(message.AccessionNumber)
                ? throw new InvalidOperationException("Simulated lost send")
                : Task.CompletedTask
        );
        using var handler = new ArchiveHttp([new(First), new(Second)]);
        await using var provider = Services(handler);
        var request = Slice with { MaxNotifications = 1 };
        await RunSlice(provider, request);
        await ChunkEverything();
        failing = locked ? [] : [First];

        async Task<SecArchiveSliceResult> Next()
        {
            await MakeDue();
            sends.Clear();
            return await RunSlice(provider, request);
        }

        await using (var other = Fixture.CreateDbContext())
        {
            await using var holding = await other.Database.BeginTransactionAsync();
            if (locked)
            {
                await other.Database.ExecuteSqlAsync(
                    $"""
                    SELECT 1 FROM "SecArchiveDocument" WHERE "AccessionNumber" = {First} FOR UPDATE
                    """
                );
            }

            // Three slices are more than one pass over two rows, wherever the first one left off.
            var sent = 0;
            for (var slice = 0; slice < 3; slice++)
                sent += (await Next()).Notifications.Sent;
            sent.Should().Be(1);
            (
                await DbContext
                    .Set<SecArchiveDocument>()
                    .AsNoTracking()
                    .SingleAsync(row => row.SentAt == null)
            )
                .AccessionNumber.Should()
                .Be(First);
            (await Progress()).NextAttemptAt.Should().NotBeNull();
        }

        failing = [];
        for (var slice = 0; slice < 2; slice++)
            await Next();
        (await DbContext.Set<SecArchiveDocument>().AsNoTracking().AnyAsync(r => r.SentAt == null))
            .Should()
            .BeFalse();
        (await Next()).NextAttemptAt.Should().BeNull();
        (await Progress()).Phase.Should().Be(SecArchivePhase.Verified);
    }

    private static async Task<SecArchiveSliceResult> RunSlice(
        ServiceProvider provider,
        SecArchiveSliceRequest request
    )
    {
        provider.GetRequiredService<ISecArchiveWorkSignal>().CompleteInitialFreshPass();
        await using var scope = provider.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<SecArchiveStorage>()
            .RunSlice(request);
    }

    private async Task<SecArchiveProgress> Progress()
    {
        await using var fresh = Fixture.CreateDbContext();
        return await fresh.Set<SecArchiveProgress>().SingleAsync();
    }

    private async Task<(string, ResolutionReason)[]> Gaps() =>
        SecArchiveCheckpointSerializer
            .Deserialize((await Progress()).Checkpoint)
            .Gaps()
            .Select(gap => (gap.Accession, gap.Reason))
            .ToArray();

    private async Task ExpireLease()
    {
        await using var fresh = Fixture.CreateDbContext();
        await fresh
            .Set<SecArchiveProgress>()
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAt, PriorSync));
    }

    private Task MakeDue() =>
        DbContext
            .Set<SecArchiveProgress>()
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.NextAttemptAt, PriorSync));

    private Task ChunkEverything() =>
        DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ChunkedAt, DateTime.UtcNow));

    private sealed class SecondPartyInsertFailure : DbCommandInterceptor
    {
        private int _inserts;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) =>
            command.CommandText.StartsWith("INSERT INTO \"SecSubmissionParty\"") && ++_inserts == 2
                ? throw new InvalidOperationException("Simulated crash")
                : ValueTask.FromResult(result);
    }

    private sealed class ProgressWriteFailure(Func<bool> fails) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) =>
            command.CommandText.StartsWith("UPDATE \"SecArchiveProgress\"") && fails()
                ? throw new InvalidOperationException("Simulated crash")
                : ValueTask.FromResult(result);
    }
}
