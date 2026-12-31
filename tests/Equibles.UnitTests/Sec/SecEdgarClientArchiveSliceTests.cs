using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Equibles.Core.Contracts;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Equibles.Integrations.Sec.Models.SecArchiveCheckpoint;
using static Equibles.Integrations.Sec.Models.SecArchiveRunResult;

namespace Equibles.UnitTests.Sec;

public class SecEdgarClientArchiveSliceTests
{
    private const string Cik = "0001234567";
    private const string OtherCik = "0007654321";
    private const string First = "0001234567-24-000001";
    private const string Second = "0001234567-24-000002";
    private const string Third = "0001234567-24-000003";
    private const string IndexFile = "CIK0001234567.json";
    private const string OtherIndexFile = "CIK0007654321.json";
    private const string PageOne = "CIK0001234567-submissions-001.json";
    private const string PageTwo = "CIK0001234567-submissions-002.json";

    private static readonly SecArchiveSelection Selection = new(
        [Cik],
        ["10-K"],
        new(2024, 1, 1),
        new(2024, 12, 31)
    );

    private static readonly SecArchiveSelection ItemSelection = new(
        [Cik],
        ["10-K", "8-K"],
        new(2024, 1, 1),
        new(2024, 12, 31)
    )
    {
        RequiredItemsByForm = new Dictionary<string, IReadOnlyCollection<string>>
        {
            ["8-K"] = ["7.01", "5.02", "7.01"],
        },
    };

    private static readonly SecArchiveSliceOptions Wide = new() { MaxDocuments = 10 };

    [Theory]
    [InlineData("8-K", "5.02,9.01", SecArchiveMatch.Selected)]
    [InlineData("8-K", "2.02,9.01", SecArchiveMatch.ExcludedItem)]
    [InlineData("8-K", "15.02", SecArchiveMatch.ExcludedItem)]
    [InlineData("8-K", null, SecArchiveMatch.UnknownItems)]
    [InlineData("8-K", "", SecArchiveMatch.UnknownItems)]
    [InlineData("8-K", "5.02,", SecArchiveMatch.UnknownItems)]
    [InlineData("8-K", "Item 5.02", SecArchiveMatch.UnknownItems)]
    [InlineData("10-K", null, SecArchiveMatch.Selected)]
    [InlineData("8-K/A", "5.02", SecArchiveMatch.ExcludedForm)]
    [InlineData(null, "5.02", SecArchiveMatch.UnknownDateOrForm)]
    public void ArchiveSelection_ExactItems_SeparatesExcludedAndUnknown(
        string form,
        string items,
        SecArchiveMatch expected
    )
    {
        var filing = Filing(First, form, items);

        ItemSelection.Normalize().Matches(filing).Should().Be(expected);
    }

    [Fact]
    public async Task ArchiveSelection_RecordedListing_SelectsExactlyTheRowsStatingAnItem()
    {
        var path = Path.Combine("TestAssets", "Sec", "ListingEvidence", "CIK0001841610.json");
        using var handler = new Handler { Respond = _ => Json(File.ReadAllText(path)) };
        var index = await BuildClient(handler).GetSubmissionsIndex("1841610");
        var selection = new SecArchiveSelection(
            ["1841610"],
            ["8-K"],
            new(2020, 1, 1),
            new(2026, 12, 31)
        )
        {
            RequiredItemsByForm = new Dictionary<string, IReadOnlyCollection<string>>
            {
                ["8-K"] = ["5.07"],
            },
        }.Normalize();
        var reports = index.RecentFilings.Where(row => row.Form == "8-K").ToArray();

        var byMatch = index.RecentFilings.ToLookup(selection.Matches);

        byMatch[SecArchiveMatch.Selected]
            .Should()
            .NotBeEmpty()
            .And.Equal(reports.Where(row => row.Items.Contains("5.07")));
        byMatch[SecArchiveMatch.ExcludedItem]
            .Should()
            .NotBeEmpty()
            .And.Equal(reports.Where(row => !row.Items.Contains("5.07")));
        byMatch[SecArchiveMatch.UnknownItems].Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveSelection_ChangedItemSet_RejectsCheckpoint()
    {
        using var handler = new Handler
        {
            Respond = request =>
                request.Filename == IndexFile
                    ? Json(Index(Cik, [new(First, "2024-01-10", "8-K", Items: "5.02")]))
                    : Document(),
        };
        var client = BuildClient(handler);
        var storage = new Storage();
        await client.EnumerateArchiveSlice(ItemSelection, Wide, new(), storage);
        var requests = handler.Requests.Count;

        Task Resume(params string[] items) =>
            client.EnumerateArchiveSlice(
                ItemSelection with
                {
                    RequiredItemsByForm = new Dictionary<string, IReadOnlyCollection<string>>
                    {
                        ["8-K"] = items,
                    },
                },
                Wide,
                storage.Restart(),
                storage
            );

        await Assert.ThrowsAsync<ArgumentException>(() => Resume("5.02"));
        await Assert.ThrowsAsync<ArgumentException>(() => Resume("5.02", "7.01", "8.01"));
        handler.Requests.Should().HaveCount(requests);
        await Resume("5.02", "7.01");
        storage.Stored.Should().Equal(First);
    }

    [Fact]
    public async Task ArchiveSlice_RestartAfterPage_DoesNotRefetchCompletedPages()
    {
        using var handler = new Handler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(
                            Cik,
                            [new(Third, "2024-09-10")],
                            [
                                new(PageOne, "2024-01-01", "2024-03-31"),
                                new(PageTwo, "2024-04-01", "2024-06-30"),
                            ]
                        )
                    ),
                    PageOne => Json(Columns([new(First, "2024-02-10")])),
                    PageTwo => Json(Columns([new(Second, "2024-05-10")])),
                    _ => Document(),
                },
        };
        var storage = new Storage();
        var options = Wide with { MaxListingRequests = 2 };

        async Task<SecArchiveSliceRun> Slice()
        {
            return await BuildClient(handler)
                .EnumerateArchiveSlice(Selection, options, storage.Restart(), storage);
        }

        var first = await Slice();
        first.Result.Status.Should().Be(Outcome.ListingDeferred);
        first.ListingRequests.Should().Be(2);
        storage.Saved.HasFreshListing.Should().BeFalse();
        storage.Saved.PartialListing.PagesRead.Should().Be(1);

        handler.Requests.Clear();
        (await Slice()).Result.Status.Should().Be(Outcome.ListingDeferred);
        handler
            .Requests.Where(request => !request.Fresh)
            .Select(request => request.Filename)
            .Should()
            .Equal(PageTwo, Second + ".txt", Third + ".txt");
        handler.Requests.Should().ContainSingle(r => r.Fresh).Which.Filename.Should().Be(IndexFile);

        // The verification is cut in two as well, and continues at its own next page.
        handler.Requests.Clear();
        (await Slice()).Result.Status.Should().Be(Outcome.Complete);
        handler.Requests.Select(request => request.Filename).Should().Equal(PageOne, PageTwo);
        storage.Saved.HasFreshListing.Should().BeTrue();
        storage.Saved.PartialListing.Should().BeNull();
        storage.Stored.Should().Equal(First, Second, Third);
    }

    [Fact]
    public async Task ArchiveSlice_OverlappingPages_RetainsAlternatesAndLargestSize()
    {
        using var handler = new Handler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(
                            Cik,
                            [new(First, "2024-02-10", Size: 10)],
                            [new(PageOne, "2024-01-01", "2024-03-31")]
                        )
                    ),
                    OtherIndexFile => Json(Index(OtherCik, [new(First, "2024-02-10", Size: 20)])),
                    PageOne => Json(Columns([new(First, "2024-02-10", Size: 500)])),
                    _ => Document(),
                },
        };
        var selection = Selection with { Ciks = [Cik, OtherCik] };
        var options = Wide with { MaxListingRequests = 2, MaxDecodedBytes = 101 };
        var storage = new Storage();

        await BuildClient(handler).EnumerateArchiveSlice(selection, options, new(), storage);
        storage.Saved.PartialListing.PagesRead.Should().Be(0);
        await BuildClient(handler)
            .EnumerateArchiveSlice(selection, options, storage.Restart(), storage);

        storage.Stored.Should().BeEmpty();
        var gap = storage.Saved.Gaps().Should().ContainSingle().Subject;
        gap.Reason.Should().Be(ResolutionReason.AdvertisedOversize);
        gap.SizeEvidenceBytes.Should().Be(500);
        gap.Entry.AlternateCiks.Prepend(gap.Entry.Cik).Should().BeEquivalentTo(Cik, OtherCik);

        // A larger budget reopens it with everything both listings said.
        await BuildClient(handler)
            .EnumerateArchiveSlice(
                selection,
                options with
                {
                    MaxDecodedBytes = 1_000,
                    MaxListingRequests = 10,
                },
                storage.Restart(),
                storage
            );
        storage.Stored.Should().Equal(First);
        storage.Saved.Gaps().Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveSlice_FinalRefresh_ReopensChangedRowsBehindCursor()
    {
        using var handler = new Handler
        {
            Respond = request =>
                request.Filename == IndexFile
                    ? Json(
                        Index(
                            Cik,
                            [
                                new(Second, "2024-02-10"),
                                new(First, "2024-01-10", request.Fresh ? "10-K" : "10-Q"),
                                .. request.Fresh
                                    ? [new Row(Third, "2024-01-20")]
                                    : Array.Empty<Row>(),
                            ]
                        )
                    )
                    : Document(),
        };
        var storage = new Storage();

        var first = await BuildClient(handler)
            .EnumerateArchiveSlice(Selection, Wide, new(), storage);
        first.Result.Status.Should().Be(Outcome.ListingChanged);
        first.Result.Changes.Select(change => change.Accession).Should().Equal(First, Third);
        storage.Stored.Should().Equal(Second);
        storage.Saved.Cursor.Accession.Should().Be(Second);

        var second = await BuildClient(handler)
            .EnumerateArchiveSlice(Selection, Wide, storage.Restart(), storage);
        second.Result.Status.Should().Be(Outcome.Complete);
        storage.Stored.Should().Equal(Second, First, Third);
    }

    // First loses its item codes' doubt and is excluded, Second gains the item, and Third, still
    // undecided, leaves the listing: only that last one is unaccounted for.
    [Fact]
    public async Task ArchiveSlice_FreshListingDecidesTheItems_KeepsOnlyTheGapThatDisappeared()
    {
        using var handler = new Handler
        {
            Respond = request =>
                request.Filename != IndexFile ? Document()
                : request.Fresh
                    ? Json(
                        Index(
                            Cik,
                            [
                                new(First, "2024-01-10", "8-K", Items: "9.01"),
                                new(Second, "2024-02-10", "8-K", Items: "5.02"),
                            ]
                        )
                    )
                : Json(
                    Index(
                        Cik,
                        [
                            new(First, "2024-01-10", "8-K"),
                            new(Second, "2024-02-10", "8-K", Items: "9.01"),
                            new(Third, "2024-03-10", "8-K"),
                        ]
                    )
                ),
        };
        var storage = new Storage();

        var first = await BuildClient(handler)
            .EnumerateArchiveSlice(ItemSelection, Wide, new(), storage);
        first.Result.Status.Should().Be(Outcome.ListingChanged);
        var second = await BuildClient(handler)
            .EnumerateArchiveSlice(ItemSelection, Wide, storage.Restart(), storage);

        storage.Stored.Should().Equal(Second);
        storage
            .Saved.Gaps()
            .Select(gap => (gap.Accession, gap.Reason))
            .Should()
            .Equal((Third, ResolutionReason.UnknownItems));
        storage.Saved.MissingAccessions.Should().Equal(Third);
        second.Result.ListingIssues.Should().ContainSingle().Which.Should().Contain(Third);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 0)]
    [InlineData(HttpStatusCode.Forbidden, 0)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    public async Task ArchiveSlice_ListingRetryAtTheCeiling_DefersWithItsBackoff(
        HttpStatusCode status,
        int retryAfter
    )
    {
        var failing = true;
        using var handler = new Handler
        {
            Respond = request =>
            {
                if (request.Filename != IndexFile)
                    return Document();
                if (!request.Fresh || !failing)
                    return Json(Index(Cik, [new(First, "2024-02-10")]));
                failing = false;
                return new(status)
                {
                    Content = new StringContent("Request Rate Threshold Exceeded"),
                    Headers = { RetryAfter = new(TimeSpan.FromSeconds(retryAfter)) },
                };
            },
        };
        var storage = new Storage();
        var options = Wide with { MaxListingRequests = 2 };

        var run = await BuildClient(handler)
            .EnumerateArchiveSlice(Selection, options, new(), storage);

        handler.Requests.Count(request => request.Filename == IndexFile).Should().Be(2);
        run.ListingRequests.Should().Be(2);
        run.Result.Status.Should().Be(Outcome.ListingDeferred);
        run.RetryAfter.Should().Be(TimeSpan.FromSeconds(retryAfter));

        var next = await BuildClient(handler)
            .EnumerateArchiveSlice(Selection, options, storage.Restart(), storage);
        next.Result.Status.Should().Be(Outcome.Complete);
        next.RetryAfter.Should().BeNull();
        storage.Stored.Should().Equal(First);
    }

    [Fact]
    public async Task ArchiveSlice_PageGoneAtTheCeiling_ReadsTheNewDirectoryInTheNextSlice()
    {
        var recut = false;
        using var handler = new Handler
        {
            Respond = request =>
            {
                switch (request.Filename)
                {
                    case IndexFile:
                        return Json(
                            Index(
                                Cik,
                                [],
                                [new(recut ? PageTwo : PageOne, "2024-01-01", "2024-03-31")]
                            )
                        );
                    case PageOne:
                        recut = true;
                        return new(HttpStatusCode.NotFound);
                    case PageTwo:
                        return Json(Columns([new(First, "2024-02-10")]));
                    default:
                        return Document();
                }
            },
        };
        var client = BuildClient(handler);
        var storage = new Storage();
        var options = Wide with { MaxListingRequests = 2 };

        var run = await client.EnumerateArchiveSlice(Selection, options, new(), storage);
        run.Result.Status.Should().Be(Outcome.ListingDeferred);
        handler.Requests.Select(request => request.Filename).Should().Equal(IndexFile, PageOne);

        // The same client still holds the old directory in memory, and must not answer with it.
        await client.EnumerateArchiveSlice(Selection, options, storage.Restart(), storage);
        handler
            .Requests.Skip(2)
            .Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, PageTwo, First + ".txt");
        storage.Stored.Should().Equal(First);
    }

    // Live work fills the shared limiter's window, so both slices are waiting for it when it frees
    // several slots at once.
    [Fact]
    public async Task ArchiveSlice_TwoReleasedByTheSharedLimiter_StillStartApart()
    {
        var clock = Stopwatch.StartNew();
        var sent = new List<TimeSpan>();
        using var handler = new Handler
        {
            Respond = request =>
            {
                if (request.Filename.StartsWith("live"))
                    return Document();
                lock (sent)
                    sent.Add(clock.Elapsed);
                return request.Filename == IndexFile
                    ? Json(Index(Cik, [new(First, "2024-02-10")]))
                    : Document();
            },
        };
        var live = BuildClient(handler);
        await Task.WhenAll(
            Enumerable
                .Range(0, 5)
                .Select(index => live.GetDocumentFileBytes("1", "0-0-0", $"live{index}"))
        );

        await Task.WhenAll(
            Enumerable
                .Range(0, 2)
                .Select(_ =>
                    BuildClient(handler, archiveRate: "4", maxOutstanding: "2")
                        .EnumerateArchiveSlice(Selection, Wide, new(), new Storage())
                )
        );

        sent.Zip(sent.Skip(1), (one, next) => next - one)
            .Should()
            .HaveCount(5)
            .And.OnlyContain(gap => gap > TimeSpan.FromMilliseconds(200));
    }

    // Live requests start before the slice and again inside each of its responses, enough to fill two
    // of the limiter's windows of five. So some are waiting whenever the slice asks, its retry and
    // the asset its storage fetches included, and the last one leaves no slot free beside it.
    [Fact]
    public async Task ArchiveSlice_UrgentWaiterWinsEveryRequestAndRetry()
    {
        var liveWaiting = 0;
        var live = new List<Task>();
        var archiveSaw = new List<(string Filename, int LiveWaiting)>();
        var throttled = false;
        SecEdgarClient liveClient = null;

        // Live work runs in its own context, not in the one the slice's requests carry.
        var liveContext = ExecutionContext.Capture();
        void StartLive(int count) =>
            ExecutionContext.Run(
                liveContext,
                _ =>
                {
                    foreach (var index in Enumerable.Range(0, count))
                    {
                        Interlocked.Increment(ref liveWaiting);
                        live.Add(liveClient.GetDocumentFileBytes("1", "0-0-0", $"live{index}"));
                    }
                },
                null
            );

        using var handler = new Handler
        {
            Respond = request =>
            {
                if (request.Filename.StartsWith("live"))
                {
                    Interlocked.Decrement(ref liveWaiting);
                    return Document();
                }

                archiveSaw.Add((request.Filename, Volatile.Read(ref liveWaiting)));
                StartLive(9);
                if (request.Filename == IndexFile)
                    return Json(Index(Cik, [new(First, "2024-02-10")]));
                if (request.Filename != First + ".txt" || throttled)
                    return Document();
                throttled = true;
                return new(HttpStatusCode.TooManyRequests);
            },
        };
        liveClient = BuildClient(handler);
        var archiveClient = BuildClient(handler);
        var storage = new Storage
        {
            OnStore = async _ =>
            {
                await archiveClient.GetDocumentFileBytes(Cik, First, "asset.jpg");
                return SecArchiveStoreOutcome.Stored;
            },
        };

        StartLive(10);
        var run = await archiveClient.EnumerateArchiveSlice(Selection, Wide, new(), storage);
        await Task.WhenAll(live);

        run.Result.Status.Should().Be(Outcome.Complete);
        archiveSaw
            .Should()
            .Equal(
                (IndexFile, 0),
                (First + ".txt", 0),
                (First + ".txt", 0),
                ("asset.jpg", 0),
                (IndexFile, 0)
            );
    }

    [Fact]
    public async Task ArchiveSlice_DefaultCeiling_StartsOneRequestASecond()
    {
        var clock = Stopwatch.StartNew();
        var sent = new List<TimeSpan>();
        using var handler = new Handler
        {
            Respond = request =>
            {
                sent.Add(clock.Elapsed);
                return request.Filename == IndexFile
                    ? Json(Index(Cik, [new(First, "2024-02-10")]))
                    : Document();
            },
        };

        await BuildClient(handler, archiveRate: null)
            .EnumerateArchiveSlice(Selection, Wide, new(), new Storage());

        sent.Zip(sent.Skip(1), (one, next) => next - one)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(gap => gap > TimeSpan.FromMilliseconds(900));
    }

    [Fact]
    public async Task ArchiveSlice_Shutdown_DoesNotAdvanceUnacknowledgedWork()
    {
        using var handler = SingleDocument(Document);
        using var stopping = new CancellationTokenSource();
        var host = Substitute.For<IHostApplicationLifetime>();
        host.ApplicationStopping.Returns(stopping.Token);
        var storage = new Storage
        {
            OnStore = _ =>
            {
                stopping.Cancel();
                return ValueTask.FromResult(SecArchiveStoreOutcome.Stored);
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BuildClient(handler, host).EnumerateArchiveSlice(Selection, Wide, new(), storage)
        );

        storage.Saved.Cursor.Should().BeNull();
        storage.Saved.Resolutions.Should().BeEmpty();

        // The document itself had landed, so the restart accounts for it without another download.
        await BuildClient(handler)
            .EnumerateArchiveSlice(Selection, Wide, storage.Restart(), storage);
        storage.Saved.Cursor.Accession.Should().Be(First);
        storage
            .Saved.Resolutions.Should()
            .ContainSingle(r => r.Reason == ResolutionReason.AlreadyHeld);
        handler.Requests.Should().ContainSingle(request => request.Filename == First + ".txt");
    }

    [Fact]
    public async Task ArchiveSlice_FailedDownload_IsRetriedLaterAndReachesTheNextFiling()
    {
        var broken = true;
        using var handler = new Handler
        {
            Respond = request =>
                request.Filename == IndexFile
                    ? Json(Index(Cik, [new(First, "2024-01-10"), new(Second, "2024-02-10")]))
                : broken && request.Filename == First + ".txt" ? Document([])
                : Document(),
        };
        var storage = new Storage();
        var options = Wide with { Retry = new() { FirstDelay = TimeSpan.Zero } };

        await BuildClient(handler).EnumerateArchiveSlice(Selection, options, new(), storage);
        storage.Stored.Should().Equal(Second);
        var gap = storage.Saved.Gaps().Should().ContainSingle().Subject;
        (gap.Accession, gap.Reason, gap.Attempts)
            .Should()
            .Be((First, ResolutionReason.RetryableFailure, 1));
        gap.RetryAt.Should().NotBeNull();

        broken = false;
        await BuildClient(handler)
            .EnumerateArchiveSlice(Selection, options, storage.Restart(), storage);
        storage.Stored.Should().Equal(Second, First);
        storage.Saved.Gaps().Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveSlice_FreshWorkBegins_WaitsInPlaceUntilItEnds()
    {
        var signal = OpenSignal();
        IDisposable freshWork = null;
        var indexAsked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var handler = new Handler
        {
            Respond = request =>
            {
                if (request.Filename != IndexFile)
                    return Document();
                if (!request.Fresh)
                    freshWork = signal.EnterFreshWork();
                indexAsked.TrySetResult();
                return Json(Index(Cik, [new(First, "2024-02-10")]));
            },
        };
        using var permit = signal.TryEnterArchive(Cik, TimeSpan.FromMinutes(1));

        var slice = BuildClient(handler)
            .EnumerateArchiveSlice(Selection, Wide with { Gate = permit }, new(), new Storage());
        // Wait for the index request first: a fixed wait alone raced a busy test host. The
        // wait after it gives a slice that did not pause the time to ask for the document.
        await indexAsked.Task.WaitAsync(TimeSpan.FromMinutes(1));
        await Task.Delay(500);
        handler.Requests.Should().ContainSingle();
        slice.IsCompleted.Should().BeFalse();

        freshWork.Dispose();
        (await slice).Result.Status.Should().Be(Outcome.Complete);
    }

    [Fact]
    public async Task ArchiveSlice_FullPassClaimsTheIssuer_YieldsBetweenDocumentsWithItsProgressSaved()
    {
        var signal = OpenSignal();
        IDisposable claim = null;
        using var handler = new Handler
        {
            Respond = request =>
                request.Filename == IndexFile
                    ? Json(Index(Cik, [new(First, "2024-01-10"), new(Second, "2024-02-10")]))
                    : Document(),
        };
        using var permit = signal.TryEnterArchive(Cik, TimeSpan.FromMinutes(1));
        var storage = new Storage
        {
            OnStore = _ =>
            {
                claim = signal.ClaimIssuer(["1234567"]);
                return ValueTask.FromResult(SecArchiveStoreOutcome.Stored);
            },
        };

        var run = await BuildClient(handler)
            .EnumerateArchiveSlice(Selection, Wide with { Gate = permit }, new(), storage);

        run.Result.Status.Should().Be(Outcome.Yielded);
        storage.Stored.Should().Equal(First);
        storage.Saved.Cursor.Accession.Should().Be(First);
        signal.TryEnterArchive(Cik, TimeSpan.Zero).Should().BeNull();
        claim.Dispose();
        signal.TryEnterArchive(Cik, TimeSpan.Zero).Should().NotBeNull();
    }

    private static SecArchiveWorkSignal OpenSignal()
    {
        var signal = new SecArchiveWorkSignal();
        signal.CompleteInitialFreshPass();
        return signal;
    }

    [Fact]
    public async Task EnumerateArchiveSlice_HostStopsDuringDocumentDownload_RethrowsWithoutRecordingFailure()
    {
        using var hostStopping = new CancellationTokenSource();
        using var explicitStop = new CancellationTokenSource();
        using var workerLinked = CancellationTokenSource.CreateLinkedTokenSource(
            explicitStop.Token,
            hostStopping.Token
        );
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(hostStopping.Token);

        using var handler = new Handler
        {
            Respond = request =>
            {
                if (request.Filename == IndexFile)
                    return Json(Index(Cik, [new(First, "2024-02-10")]));

                hostStopping.Cancel();
                throw new OperationCanceledException(workerLinked.Token);
            },
        };
        var client = new SecEdgarClient(
            new RateLimiter(100, TimeSpan.FromSeconds(1)),
            new HttpClient(handler, disposeHandler: false),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["Sec:RateLimitPauseSeconds"] = "0",
                        ["Sec:ArchiveRequestsPerSecond"] = "1000",
                    }
                )
                .Build(),
            lifetime
        );
        var state = new SecArchiveResumeState();
        var storage = new Storage();

        var act = async () =>
        {
            using var _ = WorkerLane.Enter(
                typeof(SecEdgarClientArchiveSliceTests),
                workerLinked.Token
            );
            await client.EnumerateArchiveSlice(Selection, Wide, state, storage);
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
        state.GetResolution(First).Should().BeNull();
    }

    private static SecEdgarClient BuildClient(
        HttpMessageHandler handler,
        IHostApplicationLifetime host = null,
        string archiveRate = "1000",
        string maxOutstanding = null
    ) =>
        new(
            new HttpClient(handler, disposeHandler: false),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["Sec:RateLimitPauseSeconds"] = "0",
                        ["Sec:ArchiveRequestsPerSecond"] = archiveRate,
                        ["Sec:ArchiveMaxOutstandingRequests"] = maxOutstanding,
                    }
                )
                .Build(),
            null,
            host
        );

    private static SecSubmissionFiling Filing(string accession, string form, string items) =>
        new(accession, new(2024, 2, 10), null, form, null, null, items, null, null);

    private static Handler SingleDocument(Func<HttpResponseMessage> document) =>
        new()
        {
            Respond = request =>
                request.Filename == IndexFile
                    ? Json(Index(Cik, [new(First, "2024-02-10")]))
                    : document(),
        };

    private static HttpResponseMessage Document() => Document([1, 2, 3]);

    private static HttpResponseMessage Document(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Json(object value) => Json(JsonSerializer.Serialize(value));

    private static HttpResponseMessage Json(string value) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(value, Encoding.UTF8, "application/json"),
        };

    private static object Index(string cik, Row[] recent, Page[] pages = null) =>
        new
        {
            cik,
            filings = new
            {
                recent = Columns(recent),
                files = (pages ?? []).Select(page => new
                {
                    name = page.Name,
                    filingFrom = page.From,
                    filingTo = page.To,
                }),
            },
        };

    private static object Columns(Row[] rows) =>
        new
        {
            accessionNumber = rows.Select(row => row.Accession),
            filingDate = rows.Select(row => row.Date),
            form = rows.Select(row => row.Form),
            items = rows.Select(row => row.Items),
            size = rows.Select(row => row.Size),
        };

    private sealed record Row(
        string Accession,
        string Date,
        string Form = "10-K",
        long? Size = null,
        string Items = null
    );

    private sealed record Page(string Name, string From, string To);

    private sealed record Request(string Filename, bool Fresh);

    /// <summary>Durable storage as a restart sees it: the last checkpoint survives only as text.</summary>
    private sealed class Storage : ISecArchiveSliceStorage
    {
        private string _saved;

        public List<string> Stored { get; } = [];
        public Func<string, ValueTask<SecArchiveStoreOutcome>> OnStore { get; set; }
        public SecArchiveCheckpoint Saved => SecArchiveCheckpointSerializer.Deserialize(_saved);

        public SecArchiveResumeState Restart() => new(Saved);

        public Task<IReadOnlyDictionary<string, SecArchiveStoreOutcome>> FindKnown(
            IReadOnlyList<SecArchiveListingEntry> entries,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult<IReadOnlyDictionary<string, SecArchiveStoreOutcome>>(
                entries
                    .Select(entry => entry.Filing.AccessionNumber)
                    .Where(Stored.Contains)
                    .ToDictionary(accession => accession, _ => SecArchiveStoreOutcome.AlreadyHeld)
            );

        public async ValueTask<SecArchiveStoreOutcome> Store(
            SecArchiveListingEntry entry,
            ReadOnlyMemory<byte> submission,
            CancellationToken cancellationToken
        )
        {
            var accession = entry.Filing.AccessionNumber;
            var outcome =
                OnStore == null ? SecArchiveStoreOutcome.Stored : await OnStore(accession);
            Stored.Add(accession);
            return outcome;
        }

        public Task SaveCheckpoint(
            SecArchiveCheckpoint checkpoint,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            _saved = SecArchiveCheckpointSerializer.Serialize(checkpoint);
            return Task.CompletedTask;
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Lock _lock = new();

        public Func<Request, HttpResponseMessage> Respond { get; init; }
        public List<Request> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var captured = new Request(
                request.RequestUri.Segments[^1],
                request.Headers.CacheControl?.NoCache == true
            );
            lock (_lock)
                Requests.Add(captured);
            return Task.FromResult(Respond(captured));
        }
    }
}
