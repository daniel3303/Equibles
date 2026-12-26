using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Equibles.Integrations.Sec.Models.SecArchiveCheckpoint;
using static Equibles.Integrations.Sec.Models.SecArchiveRunResult;

namespace Equibles.UnitTests.Sec;

public class SecEdgarClientArchiveTests
{
    private const string Cik = "1234567";
    private const string OtherCik = "7654321";
    private const string First = "0001234567-24-000001";
    private const string Second = "0001234567-24-000002";
    private const string Third = "0001234567-24-000003";
    private const string Day = "2024-01-10";
    private const string IndexFile = "CIK0001234567.json";
    private const string OtherIndexFile = "CIK0007654321.json";
    private const string PageOne = "CIK0001234567-submissions-001.json";
    private const string PageTwo = "CIK0001234567-submissions-002.json";
    private const string UnrelatedPage = "CIK0001234567-submissions-003.json";

    private static readonly SecArchiveSelection Selection = new(
        [Cik],
        ["10-K"],
        new(2024, 1, 1),
        new(2024, 1, 31)
    );

    [Fact]
    public async Task EnumerateArchive_RestoredAlternates_OffersOnlySelectedFilersToStorage()
    {
        using var handler = SingleDocument(() => Document([1, 2, 3]));
        using var http = new HttpClient(handler);
        ISecEdgarStorageAwareArchiveEnumerator client = BuildClient(http);
        var state = new SecArchiveResumeState(
            new()
            {
                HasFreshListing = true,
                Listing =
                [
                    new(
                        "0001234567",
                        new(
                            First,
                            new(2024, 1, 10),
                            null,
                            "10-K",
                            "filing.htm",
                            null,
                            null,
                            null,
                            null
                        )
                    )
                    {
                        AlternateCiks = [OtherCik, "0007654321", "1234567x"],
                    },
                ],
            }
        );
        var checkedRows = new List<SecArchiveListingEntry>();
        var savedRows = new List<SecArchiveListingEntry>();

        var result = await client.EnumerateArchive(
            Selection,
            new(1, 10, 10),
            state,
            (rows, _) =>
            {
                checkedRows.AddRange(rows);
                IReadOnlySet<string> held = rows.Any(r => r.AlternateCiks.Contains("0007654321"))
                    ? new HashSet<string> { First }
                    : new HashSet<string>();
                return Task.FromResult(held);
            },
            (row, _, _) =>
            {
                savedRows.Add(row);
                return ValueTask.FromResult(true);
            }
        );

        result.Status.Should().Be(Outcome.BudgetExhausted);
        checkedRows.Should().ContainSingle().Which.AlternateCiks.Should().BeEmpty();
        savedRows.Should().ContainSingle().Which.AlternateCiks.Should().BeEmpty();
        handler.Requests.Select(r => r.Filename).Should().Equal(First + ".txt");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EnumerateArchive_SameClientAndState_RechecksHeldDocuments(
        bool initiallyHeld,
        bool contentLost
    )
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename == IndexFile
                    ? Json(Index(Cik, [new(First, Day), new(Second, Day), new(Third, Day)], []))
                    : Document([1, 2, 3]),
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var state = new SecArchiveResumeState();
        var held = new HashSet<string>();
        if (initiallyHeld)
            held.Add(First);

        Task<IReadOnlySet<string>> FindStored(
            IReadOnlyList<SecArchiveListingEntry> rows,
            CancellationToken _
        ) =>
            Task.FromResult<IReadOnlySet<string>>(
                rows.Select(row => row.Filing.AccessionNumber).Where(held.Contains).ToHashSet()
            );

        ValueTask<bool> Store(
            SecArchiveListingEntry row,
            ReadOnlyMemory<byte> _,
            CancellationToken token
        ) => ValueTask.FromResult(held.Add(row.Filing.AccessionNumber));

        var first = await client.EnumerateArchive(
            Selection,
            new(1, 10, 10),
            state,
            FindStored,
            Store
        );
        first.Status.Should().Be(Outcome.BudgetExhausted);
        state
            .GetCheckpoint()
            .Resolutions.Single(r => r.Accession == First)
            .Reason.Should()
            .Be(initiallyHeld ? ResolutionReason.AlreadyHeld : ResolutionReason.Stored);
        if (contentLost)
            held.Remove(First);

        var resumed = await client.EnumerateArchive(
            Selection,
            new(4, 20, 10),
            state,
            FindStored,
            Store
        );

        resumed.Status.Should().Be(Outcome.Complete);
        held.Should().BeEquivalentTo([First, Second, Third]);
        handler
            .Requests.Count(r => r.Filename == First + ".txt")
            .Should()
            .Be((initiallyHeld ? 0 : 1) + (contentLost ? 1 : 0));
        handler.Requests.Count(r => r.Filename == IndexFile).Should().Be(2);
    }

    [Fact]
    public async Task EnumerateArchive_ExactFiltersAndSameDayLimit_ResumesFromAcknowledgments()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(
                            Cik,
                            [
                                new(Second, Day),
                                new(First, Day),
                                new("0001234567-24-000004", Day, "10-K/A"),
                                new("0001234567-24-000005", Day, "10-KT"),
                                new("0001234567-24-000006", "2024-02-01"),
                            ],
                            [
                                new(PageOne, "2024-01-01", "2024-01-01"),
                                new(UnrelatedPage, "2023-12-31", "2023-12-31"),
                            ]
                        )
                    ),
                    PageOne => Json(Columns([new(Third, "2024-01-01")])),
                    _ => Document([1, 2, 3]),
                },
        };
        using var http = new HttpClient(handler);
        ISecEdgarArchiveEnumerator client = BuildClient(http);
        var state = new SecArchiveResumeState();
        var stored = new List<string>();
        var firstBudget = new SecArchiveBudget(2, 6, 3);

        var selection = Selection with { FiledThrough = new(2024, 1, 10) };
        var firstRun = await client.EnumerateArchive(selection, firstBudget, state, Store(stored));
        var checkpoint = state.GetCheckpoint();
        var resumed = new SecArchiveResumeState(checkpoint);
        var secondRun = await client.EnumerateArchive(
            selection,
            new(2, 4, 3),
            resumed,
            Store(stored)
        );

        firstRun.Status.Should().Be(Outcome.BudgetExhausted);
        firstBudget.RemainingBytes.Should().Be(0);
        firstBudget.RemainingDocuments.Should().Be(0);
        checkpoint.Cursor.Should().Be(new Position(new(2024, 1, 10), First));
        secondRun.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(Third, First, Second);
        var completed = resumed.GetCheckpoint();
        completed.Cursor.Should().Be(new Position(new(2024, 1, 10), "0001234567-24-000005"));
        completed
            .Resolutions.Where(row => row.Reason == ResolutionReason.ExcludedForm)
            .Select(row => row.Entry.Filing.Form)
            .Should()
            .BeEquivalentTo("10-K/A", "10-KT");
        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(
                IndexFile,
                PageOne,
                Third + ".txt",
                First + ".txt",
                Second + ".txt",
                IndexFile,
                PageOne
            );
        handler
            .Requests.Where(request => request.Fresh)
            .Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, PageOne);
    }

    [Fact]
    public async Task EnumerateArchive_DisjointPagesAndReCut_ResumesFromSerializedProgress()
    {
        const string later = "0001234567-24-000004";
        const string pending = "0001234567-24-000005";
        var revised = false;
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(
                            Cik,
                            [new("0001234567-24-000006", "2024-02-01")],
                            [
                                new(PageTwo, "2024-01-20", "2024-01-31"),
                                revised
                                    ? new(UnrelatedPage, "2024-01-01", "2024-01-11")
                                    : new(PageOne, Day, "2024-01-11"),
                            ]
                        )
                    ),
                    PageOne when !revised => Json(
                        Columns([new(Third, Day), new(pending, "2024-01-11")])
                    ),
                    UnrelatedPage => Json(
                        Columns([
                            new(Third, Day),
                            new(Second, Day),
                            new(First, "2024-01-05"),
                            new(pending, "2024-01-11"),
                        ])
                    ),
                    PageTwo => Json(Columns([new(later, "2024-01-21")])),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler, disposeHandler: false);
        var state = new SecArchiveResumeState();
        var stored = new List<string>();

        var firstRun = await BuildClient(http)
            .EnumerateArchive(Selection, new(1, 10, 5), state, Store(stored));

        firstRun.Status.Should().Be(Outcome.BudgetExhausted);
        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, PageOne, Third + ".txt");
        var checkpoint = state.GetCheckpoint();
        checkpoint.Cursor.Should().Be(new Position(new(2024, 1, 10), Third));
        checkpoint.Listing.Select(row => row.Filing.AccessionNumber).Should().Equal(Third, pending);

        revised = true;
        var saved = JsonSerializer.Deserialize<SecArchiveCheckpoint>(
            JsonSerializer.Serialize(checkpoint)
        );
        var resumed = new SecArchiveResumeState(saved);
        using var resumedHttp = new HttpClient(handler, disposeHandler: false);
        var result = await BuildClient(resumedHttp)
            .EnumerateArchive(Selection, new(5, 10, 5), resumed, Store(stored));

        result.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(Third, First, Second, pending, later);
        resumed.GetCheckpoint().Cursor.Should().Be(new Position(new(2024, 1, 21), later));
        handler
            .Requests.Where(request => request.Fresh)
            .Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, UnrelatedPage, PageTwo);
    }

    [Fact]
    public async Task EnumerateArchive_OverlappingPagesAndCiks_PrefersEligibleRowAndKeepsSize()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(
                            Cik,
                            [new(First, Day, "10-K/A", 4)],
                            [new(PageOne, Day, Day), new(PageTwo, "2024-02-01", "2023-12-31")]
                        )
                    ),
                    OtherIndexFile => Json(
                        Index(OtherCik, [new(First, "2024-02-01"), new(Second, null, Size: 3)])
                    ),
                    PageOne => Json(Columns([new(Second, Day), new(First.Replace("-", ""), Day)])),
                    PageTwo => Json(Columns([new(First, Day, "10-K/A")])),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var selection = Selection with { Ciks = [OtherCik, Cik] };
        var state = new SecArchiveResumeState();
        var stored = new List<SecArchiveListingEntry>();

        var deferred = await client.EnumerateArchive(selection, new(3, 3, 5), state, Store([]));

        deferred.Status.Should().Be(Outcome.DocumentDeferred);
        deferred.Accession.Should().Be(First);
        deferred.RequiredBytes.Should().Be(4);
        state.GetCheckpoint().Cursor.Should().BeNull();
        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, OtherIndexFile, PageTwo, PageOne);

        var result = await client.EnumerateArchive(
            selection,
            new(3, 10, 5),
            state,
            (row, _, _) =>
            {
                stored.Add(row);
                return ValueTask.FromResult(true);
            }
        );

        result.Status.Should().Be(Outcome.Complete);
        stored.Select(row => row.Filing.AccessionNumber).Should().Equal(First, Second);
        stored.Select(row => row.Filing.SizeBytes).Should().Equal(4, 3);
        stored.Select(row => row.Cik).Should().Equal("0001234567", "0001234567");
    }

    [Fact]
    public async Task EnumerateArchive_SameClientAndStateAfterReCut_RefreshesStaleDirectory()
    {
        var moved = false;
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(
                            Cik,
                            [],
                            [
                                new(PageOne, "2024-01-01", "2024-01-01"),
                                new(moved ? UnrelatedPage : PageTwo, Day, Day),
                            ]
                        )
                    ),
                    PageOne => Json(Columns([new(First, "2024-01-01")])),
                    PageTwo when moved => new(HttpStatusCode.Gone),
                    UnrelatedPage => Json(Columns([new(Second, Day)])),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var state = new SecArchiveResumeState();
        var stored = new List<string>();
        var firstRun = await client.EnumerateArchive(Selection, new(1, 5, 5), state, Store(stored));

        firstRun.Status.Should().Be(Outcome.BudgetExhausted);
        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, PageOne, First + ".txt");

        moved = true;
        var resumed = await client.EnumerateArchive(Selection, new(2, 5, 5), state, Store(stored));

        resumed.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(First, Second);
        handler.Requests.Count(request => request.Filename == PageTwo).Should().Be(1);
        handler
            .Requests.Where(request => request.Fresh)
            .Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, PageOne, UnrelatedPage, IndexFile, PageOne, UnrelatedPage);
    }

    [Fact]
    public async Task EnumerateArchive_ArchivePageStillGoneAfterRefresh_DoesNotComplete()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename == IndexFile
                    ? Json(Index(Cik, [], [new(PageOne)]))
                    : new(HttpStatusCode.NotFound),
        };
        using var http = new HttpClient(handler);
        var state = new SecArchiveResumeState();
        var client = BuildClient(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.EnumerateArchive(Selection, new(2, 5, 5), state, Store([]))
        );

        error.StatusCode.Should().Be(HttpStatusCode.NotFound);
        handler
            .Requests.Select(request => (request.Filename, request.Fresh))
            .Should()
            .Equal((IndexFile, false), (PageOne, false), (IndexFile, true), (PageOne, true));
        state.GetCheckpoint().HasFreshListing.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EnumerateArchive_DuplicateAccession_TriesEachListedCikOnce(
        bool splitBudget,
        bool allMissing
    )
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(Index(Cik, [new(First, Day)])),
                    OtherIndexFile => Json(Index(OtherCik, [new(First, Day)])),
                    _ when request.Url.Contains($"/{Cik}/", StringComparison.Ordinal) => new(
                        HttpStatusCode.NotFound
                    ),
                    _ when allMissing => new(HttpStatusCode.Gone),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var state = new SecArchiveResumeState();
        var selection = Selection with { Ciks = [OtherCik, Cik] };
        var stored = new List<SecArchiveListingEntry>();
        ValueTask<bool> StoreEntry(
            SecArchiveListingEntry row,
            ReadOnlyMemory<byte> bytes,
            CancellationToken token
        )
        {
            stored.Add(row);
            return ValueTask.FromResult(true);
        }

        var budget = new SecArchiveBudget(splitBudget ? 1 : 3, 5, 5);
        var result = await client.EnumerateArchive(selection, budget, state, StoreEntry);
        if (splitBudget)
        {
            result.Status.Should().Be(Outcome.BudgetExhausted);
            stored.Should().BeEmpty();
            state.GetCheckpoint().Resolutions.Should().BeEmpty();
            state.GetCheckpoint().Cursor.Should().BeNull();
            var saved = JsonSerializer.Deserialize<SecArchiveCheckpoint>(
                JsonSerializer.Serialize(state.GetCheckpoint())
            );
            state = new(saved);
            var resumedBudget = new SecArchiveBudget(1, 5, 5);
            result = await client.EnumerateArchive(selection, resumedBudget, state, StoreEntry);
            result.Status.Should().Be(Outcome.BudgetExhausted);
            resumedBudget.RemainingDocuments.Should().Be(0);
            result = await client.EnumerateArchive(selection, new(1, 5, 5), state, StoreEntry);
        }

        result.Status.Should().Be(Outcome.Complete);
        handler
            .Requests.Where(request => request.Filename == First + ".txt")
            .Select(request => new Uri(request.Url).Segments[^3])
            .Should()
            .Equal(Cik + "/", OtherCik + "/");
        var resolution = Assert.Single(state.GetCheckpoint().Resolutions);
        if (allMissing)
        {
            stored.Should().BeEmpty();
            resolution.Reason.Should().Be(ResolutionReason.DocumentMissing);
        }
        else
        {
            Assert.Single(stored).Cik.Should().Be("0007654321");
            resolution.Reason.Should().Be(ResolutionReason.Stored);
            resolution.Entry.Should().Be(stored[0]);
        }
    }

    [Fact]
    public async Task EnumerateArchive_FreshComparisonFindsAlternate_UsesItOnCheckpointResume()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(Index(Cik, [new(First, Day)])),
                    OtherIndexFile => Json(Index(OtherCik, request.Fresh ? [new(First, Day)] : [])),
                    _ when request.Url.Contains($"/{Cik}/", StringComparison.Ordinal) => new(
                        HttpStatusCode.Gone
                    ),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var selection = Selection with { Ciks = [Cik, OtherCik] };
        var state = new SecArchiveResumeState();
        var changed = await client.EnumerateArchive(selection, new(2, 5, 5), state, Store([]));

        changed.Status.Should().Be(Outcome.ListingChanged);
        Assert.Single(changed.Changes).After.AlternateCiks.Should().Equal("0007654321");
        var saved = JsonSerializer.Deserialize<SecArchiveCheckpoint>(
            JsonSerializer.Serialize(state.GetCheckpoint())
        );
        saved.HasFreshListing.Should().BeTrue();
        var stored = new List<string>();
        var resumed = await client.EnumerateArchive(
            selection,
            new(2, 5, 5),
            new(saved),
            Store(stored)
        );

        resumed.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(First);
        handler
            .Requests.Where(request => request.Filename == First + ".txt")
            .Select(request => new Uri(request.Url).Segments[^3])
            .Should()
            .Equal(Cik + "/", OtherCik + "/");
    }

    [Fact]
    public async Task EnumerateArchive_LargerOverlappingSize_PreflightsBeforeDocumentGet()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(Cik, [new(First, Day, Size: 10)], [new(PageOne, Day, Day)])
                    ),
                    PageOne => Json(Columns([new(First, Day, Size: 200)])),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var state = new SecArchiveResumeState();

        var result = await BuildClient(http)
            .EnumerateArchive(Selection, new(2, 250, 100), state, Store([]));

        result.Status.Should().Be(Outcome.Complete);
        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, PageOne, IndexFile, PageOne);
        var resolution = Assert.Single(state.GetCheckpoint().Resolutions);
        resolution.Reason.Should().Be(ResolutionReason.AdvertisedOversize);
        resolution.SizeEvidenceBytes.Should().Be(200);
    }

    [Fact]
    public async Task EnumerateArchive_IncreasedDocumentLimit_RevisitsOversizeBehindCursor()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(Index(Cik, [new(First, Day, Size: 4), new(Second, Day)])),
                    First + ".txt" => Document([1, 2, 3, 4]),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var state = new SecArchiveResumeState();
        var stored = new List<string>();

        var limited = await client.EnumerateArchive(Selection, new(1, 5, 3), state, Store(stored));
        var resumed = await client.EnumerateArchive(Selection, new(2, 5, 4), state, Store(stored));

        limited.Status.Should().Be(Outcome.BudgetExhausted);
        resumed.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(Second, First);
        state.GetCheckpoint().Cursor.Should().Be(new Position(new(2024, 1, 10), Second));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(1, 0)]
    public async Task EnumerateArchive_ExhaustedBudget_SendsNoRequests(int count, long bytes)
    {
        using var handler = new ArchiveHandler();
        using var http = new HttpClient(handler);
        var client = BuildClient(http);

        var result = await client.EnumerateArchive(
            Selection,
            new(count, bytes, 10),
            new(),
            Store([])
        );

        result.Status.Should().Be(Outcome.BudgetExhausted);
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1e2")]
    [InlineData(" 1234567")]
    [InlineData("１２")]
    [InlineData("12345678901")]
    public async Task EnumerateArchive_InvalidAllowlist_FailsBeforeAnyRequest(string cik)
    {
        using var handler = new ArchiveHandler();
        using var http = new HttpClient(handler);
        var client = BuildClient(http);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.EnumerateArchive(
                Selection with
                {
                    Ciks = [Cik, cik],
                },
                new(1, 1, 1),
                new(),
                Store([])
            )
        );

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task EnumerateArchive_InvalidAccessionAndOversize_RecordsExactReasons()
    {
        const string invalid = "../unsafe";
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(Cik, [new(invalid, Day), new(First, Day, Size: 6), new(Second, Day)])
                    ),
                    _ => Document([1, 2, 3, 4, 5, 6]),
                },
        };
        using var http = new HttpClient(handler);
        var budget = new SecArchiveBudget(2, 8, 5);
        var state = new SecArchiveResumeState();

        var result = await BuildClient(http).EnumerateArchive(Selection, budget, state, Store([]));

        result.Status.Should().Be(Outcome.Complete);
        state
            .GetCheckpoint()
            .Resolutions.Select(row => row.Reason)
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    ResolutionReason.InvalidAccession,
                    ResolutionReason.AdvertisedOversize,
                    ResolutionReason.IdentityLengthOversize,
                }
            );
        budget.RemainingBytes.Should().Be(8);
        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, Second + ".txt", IndexFile);
        handler
            .Requests[1]
            .Url.Should()
            .Be(
                "https://www.sec.gov/Archives/edgar/data/1234567/000123456724000002/"
                    + Second
                    + ".txt"
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnumerateArchive_LengthHintExceedsBudget_DefersWithoutReading(bool advertised)
    {
        using var handler = SingleDocument(
            () => Document([1, 2, 3, 4]),
            size: advertised ? 4 : null
        );
        using var http = new HttpClient(handler);
        var budget = new SecArchiveBudget(2, 3, 6);
        var stored = new List<string>();
        var state = new SecArchiveResumeState();

        var result = await BuildClient(http)
            .EnumerateArchive(Selection, budget, state, Store(stored));

        result
            .Should()
            .Be(
                new SecArchiveRunResult(Outcome.DocumentDeferred)
                {
                    Accession = First,
                    RequiredBytes = 4,
                }
            );
        stored.Should().BeEmpty();
        budget.RemainingBytes.Should().Be(3);
        handler.Requests.Count.Should().Be(advertised ? 1 : 2);
    }

    [Theory]
    [InlineData(5, Outcome.DocumentDeferred)]
    [InlineData(6, Outcome.BudgetExhausted)]
    public async Task EnumerateArchive_UnknownLengthAtCeiling_ChargesAndBoundsProbe(
        long bytes,
        Outcome outcome
    )
    {
        var source = new TestReadStream([1, 2, 3, 4, 5, 6, 7]);
        using var handler = SingleDocument(() => StreamDocument(source));
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var state = new SecArchiveResumeState();
        var budget = new SecArchiveBudget(3, bytes, 5);

        var result = await client.EnumerateArchive(Selection, budget, state, Store([]));

        result.Status.Should().Be(outcome);
        source.Delivered.Should().Be((int)bytes);
        budget.RemainingBytes.Should().Be(0);
        var checkpoint = state.GetCheckpoint();
        if (bytes == 6)
        {
            checkpoint.Resolutions.Single().Reason.Should().Be(ResolutionReason.DecodedOversize);
            return;
        }

        checkpoint.ReadBounds.Should().Equal(new ReadBound(First, 5, 6));
        var requestsBeforeResume = handler.Requests.Count;
        var retry = await client.EnumerateArchive(
            Selection,
            new(3, bytes, 5),
            new(checkpoint),
            Store([])
        );
        retry.Status.Should().Be(Outcome.DocumentDeferred);
        handler.Requests.Count.Should().Be(requestsBeforeResume);
    }

    [Fact]
    public async Task EnumerateArchive_UnacknowledgedStorage_StopsAtLastAcknowledgedAccession()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(
                            Cik,
                            [new(First, Day), new(Second, Day)],
                            [new(PageOne, "2024-01-11", "2024-01-11")]
                        )
                    ),
                    PageOne => Json(Columns([new(Third, "2024-01-11")])),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var state = new SecArchiveResumeState();
        var stored = new List<string>();

        var first = await client.EnumerateArchive(
            Selection,
            new(4, 5, 3),
            state,
            (row, _, _) =>
            {
                if (row.Filing.AccessionNumber != First)
                    return ValueTask.FromResult(false);
                stored.Add(First);
                return ValueTask.FromResult(true);
            }
        );
        var checkpoint = state.GetCheckpoint();

        first.Status.Should().Be(Outcome.StorageUnacknowledged);
        checkpoint.Cursor.Should().Be(new Position(new(2024, 1, 10), First));
        checkpoint.Resolutions.Should().ContainSingle().Which.Accession.Should().Be(First);
        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, First + ".txt", Second + ".txt");

        var retry = await client.EnumerateArchive(Selection, new(4, 5, 3), state, Store(stored));

        retry.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(First, Second, Third);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("zlib")]
    [InlineData("br")]
    public async Task EnumerateArchive_CompressedBody_ChargesDecodedBytes(string format)
    {
        var raw = Enumerable.Repeat((byte)42, 100).ToArray();
        using var handler = SingleDocument(() => Compressed(format, raw));
        using var http = new HttpClient(handler);
        var budget = new SecArchiveBudget(2, 101, 100);
        var stored = Array.Empty<byte>();

        var result = await BuildClient(http)
            .EnumerateArchive(
                Selection,
                budget,
                new(),
                (_, bytes, _) =>
                {
                    stored = bytes.ToArray();
                    return ValueTask.FromResult(true);
                }
            );

        result.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(raw);
        budget.RemainingBytes.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnumerateArchive_CorruptBufferedGzipTrailer_ChargesObservedBytesAndCanResume(
        bool multipleMembers
    )
    {
        var raw = Enumerable.Repeat((byte)42, 100).ToArray();
        var encoded = multipleMembers
            ? Compress("gzip", raw[..40]).Concat(Compress("gzip", raw[40..])).ToArray()
            : Compress("gzip", raw);
        encoded[^8] ^= 1;
        var corrupt = true;
        var wireReads = 0;
        using var handler = SingleDocument(() =>
        {
            if (!corrupt)
                return Compressed("gzip", raw);

            var source = new TestReadStream(encoded, onData: () => wireReads++);
            var response = StreamDocument(source);
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        });
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var budget = new SecArchiveBudget(3, 200, 150);
        var state = new SecArchiveResumeState();
        var stored = new List<string>();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.EnumerateArchive(Selection, budget, state, Store(stored))
        );

        wireReads.Should().Be(1);
        budget.RemainingBytes.Should().Be(49);
        state.GetCheckpoint().ReadBounds.Should().Equal(new ReadBound(First, 100, 100));
        state.GetCheckpoint().Resolutions.Should().BeEmpty();
        stored.Should().BeEmpty();

        corrupt = false;
        var deferred = await client.EnumerateArchive(Selection, budget, state, Store(stored));
        deferred.Status.Should().Be(Outcome.DocumentDeferred);
        deferred.RequiredBytes.Should().Be(100);
        handler.Requests.Count(request => request.Filename == First + ".txt").Should().Be(1);

        var resumed = await client.EnumerateArchive(
            Selection,
            new(2, 101, 100),
            state,
            Store(stored)
        );

        resumed.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(First);
    }

    [Fact]
    public async Task EnumerateArchive_WireSizeExceedsDecodedBudget_DoesNotApplyAsIdentity()
    {
        using var handler = SingleDocument(() => Compressed("gzip", [42, 43]));
        using var http = new HttpClient(handler);
        var budget = new SecArchiveBudget(2, 3, 2);
        var stored = new List<string>();

        var result = await BuildClient(http)
            .EnumerateArchive(Selection, budget, new(), Store(stored));

        result.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(First);
        budget.RemainingBytes.Should().Be(1);
    }

    [Fact]
    public async Task EnumerateArchive_MultiMemberGzip_ChargesEveryMember()
    {
        using var output = new MemoryStream();
        using (var first = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
            first.WriteByte(42);
        using (var second = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
            second.WriteByte(43);
        using var handler = SingleDocument(() =>
        {
            var response = Document(output.ToArray());
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        });
        using var http = new HttpClient(handler);
        var budget = new SecArchiveBudget(2, 3, 2);
        var stored = new List<string>();

        var result = await BuildClient(http)
            .EnumerateArchive(Selection, budget, new(), Store(stored));

        result.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(First);
        budget.RemainingBytes.Should().Be(1);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("zlib")]
    [InlineData("br")]
    public async Task EnumerateArchive_TruncatedCompressedBody_RejectsEvenWithMatchingWireLength(
        string format
    )
    {
        using var handler = SingleDocument(() =>
            Compressed(format, Enumerable.Repeat((byte)42, 100).ToArray(), truncate: true)
        );
        using var http = new HttpClient(handler);
        var budget = new SecArchiveBudget(2, 200, 150);
        var state = new SecArchiveResumeState();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BuildClient(http).EnumerateArchive(Selection, budget, state, Store([]))
        );

        state.GetCheckpoint().Resolutions.Should().BeEmpty();
        state.GetCheckpoint().Cursor.Should().BeNull();
        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, First + ".txt");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EnumerateArchive_PartialFailureOrCancellation_PreservesByteCharge(
        bool cancel,
        bool hostStops
    )
    {
        using var cancellation = new CancellationTokenSource();
        var host = Substitute.For<IHostApplicationLifetime>();
        host.ApplicationStopping.Returns(hostStops ? cancellation.Token : CancellationToken.None);
        var source = new TestReadStream(
            [42, 42],
            () =>
            {
                if (!cancel)
                    throw new IOException("Broken connection");
                cancellation.Cancel();
            }
        );
        using var handler = SingleDocument(() => StreamDocument(source), 2);
        using var http = new HttpClient(handler);
        var budget = new SecArchiveBudget(2, 10, 5);
        var state = new SecArchiveResumeState();
        var client = BuildClient(http, host);
        var token = hostStops ? CancellationToken.None : cancellation.Token;

        var run = client.EnumerateArchive(Selection, budget, state, Store([]), token);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else
            await Assert.ThrowsAsync<IOException>(() => run);

        budget.RemainingBytes.Should().Be(8);
        var checkpoint = state.GetCheckpoint();
        checkpoint.Resolutions.Should().BeEmpty();
        checkpoint.ReadBounds.Should().Equal(new ReadBound(First, 2, 2));
        checkpoint.Cursor.Should().BeNull();
    }

    [Fact]
    public async Task EnumerateArchive_TruncatedIdentityLength_CannotAcknowledgePartialBody()
    {
        using var handler = SingleDocument(() =>
            StreamDocument(new TestReadStream([1, 2]), contentLength: 3)
        );
        using var http = new HttpClient(handler);
        var budget = new SecArchiveBudget(2, 10, 5);
        var stored = new List<string>();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BuildClient(http).EnumerateArchive(Selection, budget, new(), Store(stored))
        );

        stored.Should().BeEmpty();
        budget.RemainingBytes.Should().Be(8);
    }

    [Fact]
    public async Task EnumerateArchive_ReCutWithGapAndCorrection_ResumesWithoutDuplicateStorage()
    {
        var revised = false;
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(
                        Index(
                            Cik,
                            [new(First, null), new(Second, Day)],
                            revised && request.Fresh ? [new(PageTwo)] : [new(PageOne)]
                        )
                    ),
                    OtherIndexFile => Json(Index(OtherCik, [new(Second, Day)])),
                    PageOne => Json(Columns([new(First.Replace("-", ""), Day), new(Third, Day)])),
                    PageTwo => Json(Columns([new(First, "2024-01-02"), new(Second, Day)])),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        await client.GetSubmissionsArchivePage(Cik, PageOne);
        revised = true;
        var selection = Selection with { Ciks = [OtherCik, Cik, "0001234567"] };
        var checkpoint = new SecArchiveCheckpoint
        {
            Resolutions = [new(Second.Replace("-", ""), ResolutionReason.AlreadyHeld)],
        };
        var state = new SecArchiveResumeState(checkpoint);
        var stored = new List<string>();
        var budget = new SecArchiveBudget(10, 10, 2);

        var corrected = await client.EnumerateArchive(selection, budget, state, Store(stored));
        var blocked = await client.EnumerateArchive(selection, budget, state, Store(stored));
        var missing = state.GetCheckpoint();
        var accepted = new SecArchiveResumeState(
            missing with
            {
                Resolutions = missing
                    .Resolutions.Where(row => row.Accession != Third)
                    .Append(new(Third, ResolutionReason.Tombstone))
                    .ToArray(),
            }
        );
        var complete = await client.EnumerateArchive(selection, budget, accepted, Store(stored));

        corrected.Status.Should().Be(Outcome.ListingChanged);
        corrected.Changes.Select(change => change.Accession).Should().Equal(First, Third);
        blocked.Status.Should().Be(Outcome.ListingIncomplete);
        blocked.ListingIssues.Should().ContainSingle().Which.Should().Contain(Third);
        complete.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(First, Third);
        handler
            .Requests.Where(request => request.Filename.EndsWith(".txt"))
            .Select(request => request.Filename)
            .Should()
            .Equal(First + ".txt", Third + ".txt");
        handler
            .Requests.Where(request => request.Fresh)
            .Select(request => request.Filename)
            .Should()
            .Equal(
                IndexFile,
                OtherIndexFile,
                PageTwo,
                IndexFile,
                OtherIndexFile,
                PageTwo,
                IndexFile,
                OtherIndexFile,
                PageTwo
            );
    }

    [Theory]
    [InlineData("10-K", null)]
    [InlineData(null, "2024-01-02")]
    public async Task EnumerateArchive_UnknownMetadataBehindCursor_IsRetriedOnCorrection(
        string form,
        string date
    )
    {
        var freshScans = 0;
        using var handler = new ArchiveHandler
        {
            Respond = request =>
            {
                if (request.Filename != IndexFile)
                    return Document([42]);

                if (request.Fresh)
                    freshScans++;

                return Json(
                    Index(
                        Cik,
                        freshScans switch
                        {
                            0 or 1 => [new(Second, date, form), new(Third, Day)],
                            _ =>
                            [
                                new(First, "2024-01-01"),
                                new(Second, "2024-01-02"),
                                new(Third, Day),
                            ],
                        }
                    )
                );
            },
        };
        using var http = new HttpClient(handler);
        var client = BuildClient(http);
        var state = new SecArchiveResumeState(
            new SecArchiveCheckpoint
            {
                Cursor = new(new(2024, 1, 10), Third),
                Resolutions = [new(Third, ResolutionReason.AlreadyHeld)],
            }
        );
        var stored = new List<string>();
        var budget = new SecArchiveBudget(10, 10, 2);

        var incomplete = await client.EnumerateArchive(Selection, budget, state, Store(stored));
        state
            .GetCheckpoint()
            .Resolutions.Should()
            .Contain(row =>
                row.Accession == Second && row.Reason == ResolutionReason.UnknownDateOrForm
            );
        var changed = await client.EnumerateArchive(Selection, budget, state, Store(stored));
        var complete = await client.EnumerateArchive(Selection, budget, state, Store(stored));

        incomplete.Status.Should().Be(Outcome.ListingIncomplete);
        incomplete.ListingIssues.Should().ContainSingle().Which.Should().Contain(Second);
        changed.Status.Should().Be(Outcome.ListingChanged);
        changed.Changes.Select(change => change.Accession).Should().Equal(First, Second);
        complete.Status.Should().Be(Outcome.Complete);
        stored.Should().Equal(First, Second);
        freshScans.Should().Be(3);
    }

    [Fact]
    public async Task EnumerateArchive_FreshArchiveFails_CannotVerifyCachedPage()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(Index(Cik, [], [new(PageOne)])),
                    PageOne when request.Fresh => new(HttpStatusCode.NotFound),
                    PageOne => Json(Columns([new(First, Day)])),
                    _ => Document([42]),
                },
        };
        using var http = new HttpClient(handler);
        var stored = new List<string>();
        var state = new SecArchiveResumeState();

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            BuildClient(http).EnumerateArchive(Selection, new(3, 10, 3), state, Store(stored))
        );

        stored.Should().Equal(First);
        state.GetCheckpoint().Cursor.Should().Be(new Position(new(2024, 1, 10), First));
        handler
            .Requests.Where(request => request.Fresh)
            .Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, PageOne);
    }

    [Fact]
    public async Task EnumerateArchive_ArchiveFewerRowsThanDirectory_DoesNotComplete()
    {
        using var handler = new ArchiveHandler
        {
            Respond = request =>
                request.Filename switch
                {
                    IndexFile => Json(Index(Cik, [], [new(PageOne, Count: 2)])),
                    PageOne => Json(Columns([new(First, Day)])),
                    _ => new(HttpStatusCode.Gone),
                },
        };
        using var http = new HttpClient(handler);
        var state = new SecArchiveResumeState();

        var result = await BuildClient(http)
            .EnumerateArchive(Selection, new(3, 10, 5), state, Store([]));

        result.Status.Should().Be(Outcome.ListingIncomplete);
        result.ListingIssues.Should().ContainSingle().Which.Should().Contain(PageOne);
        state
            .GetCheckpoint()
            .Resolutions.Single()
            .Reason.Should()
            .Be(ResolutionReason.DocumentMissing);
        state.GetCheckpoint().Cursor.Should().Be(new Position(new(2024, 1, 10), First));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public async Task EnumerateArchive_ForbiddenBodyExceedsReadLimit_ClassifiesBoundedPrefix(
        bool gzip,
        bool ceiling,
        bool throttled
    )
    {
        var lead = throttled ? "Request Rate Threshold Exceeded" : "Access denied";
        var payload = Encoding.UTF8.GetBytes(lead + new string('x', 200));
        var available = ceiling ? 42 : 40;
        using var handler = SingleDocument(
            () =>
            {
                var response = gzip ? Compressed("gzip", payload) : Document(payload);
                response.StatusCode = HttpStatusCode.Forbidden;
                return response;
            },
            size: 3
        );
        using var http = new HttpClient(handler);
        var notifier = Substitute.For<ISecRateLimitNotifier>();
        var client = BuildClient(http, notifier: notifier);
        var budget = new SecArchiveBudget(1, available, ceiling ? 40 : 100);
        var state = new SecArchiveResumeState();
        var stored = new List<string>();

        if (throttled)
        {
            var result = await client.EnumerateArchive(Selection, budget, state, Store(stored));
            result.Status.Should().Be(Outcome.DocumentDeferred);
            result.RequiredBytes.Should().Be(3);
            await notifier.Received(1).RateLimited(TimeSpan.Zero, Arg.Any<string>());
        }
        else
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.EnumerateArchive(Selection, budget, state, Store(stored))
            );
            error.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            await notifier.DidNotReceive().RateLimited(Arg.Any<TimeSpan>(), Arg.Any<string>());
        }

        handler
            .Requests.Select(request => request.Filename)
            .Should()
            .Equal(IndexFile, First + ".txt");
        budget.RemainingBytes.Should().Be(available - 40);
        stored.Should().BeEmpty();
    }

    [Fact]
    public async Task EnumerateArchive_FinalThreshold_ChargesTheBudgetWithoutDeferringARetry()
    {
        var title = Encoding.UTF8.GetBytes("Request Rate Threshold Exceeded");
        var attempts = 0;
        using var handler = SingleDocument(
            () =>
            {
                if (++attempts <= 10)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Headers = { RetryAfter = new(TimeSpan.Zero) },
                    };
                var response = Compressed("gzip", title);
                response.StatusCode = HttpStatusCode.Forbidden;
                return response;
            },
            size: 2
        );
        using var http = new HttpClient(handler);
        var notifier = Substitute.For<ISecRateLimitNotifier>();
        var client = BuildClient(http, notifier: notifier);
        var budget = new SecArchiveBudget(1, title.Length, 128);

        // A retry decision with no remaining bytes would defer the document instead of surfacing 403.
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.EnumerateArchive(Selection, budget, new(), Store([]))
        );

        error.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        attempts.Should().Be(11);
        budget.RemainingBytes.Should().Be(0);
        await notifier.Received(1).RateLimited(TimeSpan.Zero, Arg.Any<string>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task EnumerateArchive_ForbiddenThrottleBody_ChargesBytesBeforeRetry(
        int remainingBytes
    )
    {
        var throttle = Encoding.UTF8.GetBytes("Request Rate Threshold Exceeded");
        var attempt = 0;
        using var handler = SingleDocument(
            () =>
            {
                if (attempt++ != 0)
                    return Document([42, 43]);

                var response =
                    remainingBytes == 0 ? Document(throttle) : Compressed("gzip", throttle);
                response.StatusCode = HttpStatusCode.Forbidden;
                return response;
            },
            size: 2
        );
        using var http = new HttpClient(handler);
        var notifier = Substitute.For<ISecRateLimitNotifier>();
        var client = BuildClient(http, notifier: notifier);
        var budget = new SecArchiveBudget(2, throttle.Length + remainingBytes, 128);
        var stored = new List<string>();
        var state = new SecArchiveResumeState();

        var result = await client.EnumerateArchive(Selection, budget, state, Store(stored));

        await notifier
            .Received(1)
            .RateLimited(TimeSpan.Zero, Arg.Is<string>(url => url.EndsWith(First + ".txt")));
        budget.RemainingBytes.Should().Be(remainingBytes < 2 ? remainingBytes : 0);
        budget.RemainingDocuments.Should().Be(1);
        if (remainingBytes < 2)
        {
            result.Status.Should().Be(Outcome.DocumentDeferred);
            result.RequiredBytes.Should().Be(2);
            attempt.Should().Be(1);
            stored.Should().BeEmpty();
            state.GetCheckpoint().Cursor.Should().BeNull();
        }
        else
        {
            result.Status.Should().Be(Outcome.BudgetExhausted);
            attempt.Should().Be(2);
            stored.Should().Equal(First);
            state.GetCheckpoint().Cursor.Should().Be(new Position(new(2024, 1, 10), First));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnumerateArchive_EmptySuccessfulDocument_LeavesAccessionUnacknowledged(
        bool contentLengthKnown
    )
    {
        using var handler = SingleDocument(() =>
            StreamDocument(new TestReadStream([]), contentLengthKnown ? 0 : null)
        );
        using var http = new HttpClient(handler);
        var state = new SecArchiveResumeState();
        var stored = new List<string>();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BuildClient(http).EnumerateArchive(Selection, new(2, 10, 5), state, Store(stored))
        );

        stored.Should().BeEmpty();
        state.GetCheckpoint().Cursor.Should().BeNull();
        state.GetCheckpoint().Resolutions.Should().BeEmpty();
    }

    private static SecEdgarClient BuildClient(
        HttpClient http,
        IHostApplicationLifetime host = null,
        ISecRateLimitNotifier notifier = null
    )
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string> { ["Sec:RateLimitPauseSeconds"] = "0" }
            )
            .Build();
        return new(http, NullLogger<SecEdgarClient>.Instance, configuration, notifier, host);
    }

    private static Func<
        SecArchiveListingEntry,
        ReadOnlyMemory<byte>,
        CancellationToken,
        ValueTask<bool>
    > Store(List<string> stored) =>
        (row, _, _) =>
        {
            stored.Add(row.Filing.AccessionNumber);
            return ValueTask.FromResult(true);
        };

    private static ArchiveHandler SingleDocument(
        Func<HttpResponseMessage> response,
        long? size = null
    ) =>
        new()
        {
            Respond = request =>
                request.Filename == IndexFile
                    ? Json(Index(Cik, [new(First, Day, Size: size)]))
                    : response(),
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
                    filingCount = page.Count,
                }),
            },
        };

    private static object Columns(Row[] rows) =>
        new
        {
            accessionNumber = rows.Select(row => row.Accession),
            filingDate = rows.Select(row => row.Date),
            form = rows.Select(row => row.Form),
            size = rows.Select(row => row.Size),
        };

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(value),
                Encoding.UTF8,
                "application/json"
            ),
        };

    private static HttpResponseMessage Document(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage StreamDocument(Stream stream, long? contentLength = null)
    {
        var content = new StreamContent(stream);
        content.Headers.ContentLength = contentLength;
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Compressed(
        string format,
        byte[] bytes,
        bool truncate = false
    )
    {
        var encoded = Compress(format, bytes);
        var response = Document(truncate ? encoded[..^1] : encoded);
        response.Content.Headers.ContentEncoding.Add(format == "zlib" ? "deflate" : format);
        return response;
    }

    private static byte[] Compress(string format, byte[] bytes)
    {
        using var output = new MemoryStream();
        using (
            Stream encoder = format switch
            {
                "gzip" => new GZipStream(output, CompressionMode.Compress, leaveOpen: true),
                "deflate" => new DeflateStream(output, CompressionMode.Compress, leaveOpen: true),
                "zlib" => new ZLibStream(output, CompressionMode.Compress, leaveOpen: true),
                "br" => new BrotliStream(output, CompressionMode.Compress, leaveOpen: true),
                _ => throw new ArgumentOutOfRangeException(nameof(format)),
            }
        )
        {
            encoder.Write(bytes);
        }

        return output.ToArray();
    }

    private sealed record Row(
        string Accession,
        string Date,
        string Form = "10-K",
        long? Size = null
    );

    private sealed record Page(
        string Name,
        string From = null,
        string To = null,
        int? Count = null
    );

    private sealed record Request(string Filename, string Url, bool Fresh);

    private sealed class ArchiveHandler : HttpMessageHandler
    {
        public Func<Request, HttpResponseMessage> Respond { get; init; }
        public List<Request> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var captured = new Request(
                request.RequestUri.Segments[^1],
                request.RequestUri.AbsoluteUri,
                request.Headers.CacheControl?.NoCache == true
            );
            Requests.Add(captured);
            return Task.FromResult(Respond(captured));
        }
    }

    private sealed class TestReadStream(byte[] bytes, Action afterBody = null, Action onData = null)
        : Stream
    {
        public int Delivered { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (Delivered == bytes.Length)
                afterBody?.Invoke();

            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(bytes.Length - Delivered, buffer.Length);
            bytes.AsMemory(Delivered, count).CopyTo(buffer);
            Delivered += count;
            if (count != 0)
                onData?.Invoke();
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
