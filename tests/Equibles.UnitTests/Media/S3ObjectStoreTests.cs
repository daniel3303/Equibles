using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Equibles.Media.BusinessLogic.Configuration;
using Equibles.Media.BusinessLogic.Storage.Objects;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.UnitTests.Media;

/// <summary>
/// How the store's operations map onto S3 requests: a missing object reads as a missing file, a
/// range read learns the object's length from its first window, and a removal is only ever one
/// the bucket can undo.
/// </summary>
public class S3ObjectStoreTests
{
    private const string Key = "blob/sha256/aa/bb/object";

    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();
    private readonly S3ObjectStore _store;

    public S3ObjectStoreTests()
    {
        _store = new S3ObjectStore(
            new ObjectStoreOptions
            {
                Enabled = true,
                Bucket = "media",
                KeyPrefix = "store/",
            },
            _s3
        );
    }

    private static AmazonS3Exception Status(HttpStatusCode status, string code = null) =>
        new("refused") { StatusCode = status, ErrorCode = code };

    private S3ObjectStore ImpatientStore() =>
        new(
            new ObjectStoreOptions
            {
                Enabled = true,
                Bucket = "media",
                LookupTimeout = TimeSpan.FromMilliseconds(50),
            },
            _s3
        );

    private sealed class TrackedBody : MemoryStream
    {
        public bool Released { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Released = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>A download whose bytes never arrive.</summary>
    private sealed class SilentBody : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private void BucketVersioning(VersionStatus status) =>
        _s3.GetBucketVersioningAsync(
                Arg.Any<GetBucketVersioningRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new GetBucketVersioningResponse
                {
                    VersioningConfig = new S3BucketVersioningConfig { Status = status },
                }
            );

    private static S3ObjectVersion Version(string key, string id, bool latest, bool removal) =>
        new()
        {
            Key = key,
            VersionId = id,
            IsLatest = latest,
            IsDeleteMarker = removal,
            Size = removal ? 0 : 7,
            LastModified = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        };

    [Fact]
    public async Task Length_OfAMissingObject_IsNull_AndOfAStoredOneItsSize()
    {
        _s3.GetObjectMetadataAsync(
                Arg.Is<GetObjectMetadataRequest>(r => r.Key == "store/missing"),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(Status(HttpStatusCode.NotFound));
        _s3.GetObjectMetadataAsync(
                Arg.Is<GetObjectMetadataRequest>(r =>
                    r.Key == "store/" + Key && r.BucketName == "media"
                ),
                Arg.Any<CancellationToken>()
            )
            .Returns(new GetObjectMetadataResponse { ContentLength = 42 });

        (await _store.Length("missing")).Should().BeNull();
        (await _store.Length(Key)).Should().Be(42);
    }

    // The dedup check: an object uploaded in one request carries its bytes' MD5 as its tag.
    [Theory]
    [InlineData("\"5d41402abc4b2a76b9719d911017c592\"", 5, true)] // the MD5 of "hello"
    [InlineData("\"00000000000000000000000000000000\"", 5, false)] // same length, other bytes
    [InlineData("\"5d41402abc4b2a76b9719d911017c592\"", 6, false)] // another length
    [InlineData("\"9b2cf535f27731c974343645a3985328-3\"", 5, true)] // uploaded in parts: length only
    [InlineData(null, 5, true)]
    public async Task Holds_ComparesTheLength_AndTheChecksumWhereTheTagIsOne(
        string tag,
        long length,
        bool expected
    )
    {
        _s3.GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new GetObjectMetadataResponse { ContentLength = length, ETag = tag });

        (await _store.Holds(Key, "hello"u8.ToArray())).Should().Be(expected);
    }

    // Under a managed or customer key the tag has an MD5's shape and is not one: comparing it
    // would upload content the bucket already holds again on every save.
    [Fact]
    public async Task Holds_UnderAKeyThatChangesTheTag_ComparesTheLengthOnly()
    {
        var notTheMd5 = "\"00000000000000000000000000000000\"";
        _s3.GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new GetObjectMetadataResponse
                {
                    ContentLength = 5,
                    ETag = notTheMd5,
                    ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS,
                },
                new GetObjectMetadataResponse
                {
                    ContentLength = 5,
                    ETag = notTheMd5,
                    ServerSideEncryptionCustomerMethod = ServerSideEncryptionCustomerMethod.AES256,
                },
                new GetObjectMetadataResponse
                {
                    ContentLength = 5,
                    ETag = notTheMd5,
                    ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256,
                }
            );

        (await _store.Holds(Key, "hello"u8.ToArray())).Should().BeTrue();
        (await _store.Holds(Key, "hello"u8.ToArray())).Should().BeTrue();
        (await _store.Holds(Key, "hello"u8.ToArray())).Should().BeFalse();
    }

    [Fact]
    public async Task Holds_IsFalseForAMissingObject()
    {
        _s3.GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(Status(HttpStatusCode.NotFound));

        (await _store.Holds(Key, [1])).Should().BeFalse();
    }

    // What a read of a missing file throws on disk, so callers treat both stores alike.
    [Fact]
    public async Task Get_OfAMissingObject_ThrowsFileNotFound()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(Status(HttpStatusCode.NotFound));

        var get = () => _store.Get(Key);
        var open = () => _store.OpenRead(Key);

        await get.Should().ThrowAsync<FileNotFoundException>();
        await open.Should().ThrowAsync<FileNotFoundException>();
    }

    // A caller that re-fetches a lost file must not do so for every file because the bucket's
    // name is wrong.
    [Fact]
    public async Task Get_FromABucketThatDoesNotExist_StaysAnErrorAndIsNoMissingFile()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(Status(HttpStatusCode.NotFound, "NoSuchBucket"));

        var get = () => _store.Get(Key);

        (await get.Should().ThrowAsync<IOException>())
            .Which.Should()
            .NotBeOfType<FileNotFoundException>();
    }

    // On disk a store that is away throws an IOException, and callers ask "was this the store?"
    // of exactly that: a bucket that refuses, fails or cannot be reached must read the same,
    // on a lookup, a download, an upload and a removal alike.
    [Fact]
    public async Task ABucketThatRefusesFailsOrCannotBeReached_ThrowsWhatADiskThatIsAwayThrows()
    {
        BucketVersioning(VersionStatus.Enabled);
        _s3.GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(Status(HttpStatusCode.ServiceUnavailable));
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("No route to host"));
        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(Status(HttpStatusCode.Forbidden));
        _s3.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Amazon.Runtime.AmazonClientException("The connection was reset."));

        var calls = new Func<Task>[]
        {
            () => _store.Length(Key),
            () => _store.Holds(Key, [1]),
            () => _store.Get(Key),
            () => _store.OpenRead(Key),
            () => _store.Put(Key, [1]),
            () => _store.Trash(Key),
        };

        foreach (var call in calls)
        {
            (await call.Should().ThrowAsync<IOException>())
                .Which.Should()
                .NotBeOfType<FileNotFoundException>();
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ARequestTheBucketNeverAnswers_GivesUpAfterTheLookupLimit()
    {
        _s3.GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return new GetObjectMetadataResponse();
            });
        var store = ImpatientStore();
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        var lookup = () => store.Length(Key);
        var cancelled = () => store.Length(Key, stopped.Token);

        (await lookup.Should().ThrowAsync<IOException>()).WithMessage("*did not answer within*");
        // The caller's own stop is still a cancellation, not a timeout.
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact(Timeout = 30_000)]
    public async Task ADownloadTheBucketNeverAnswers_IsAskedOnceMoreWithinTheLimit()
    {
        var asked = 0;
        var answering = 2;
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (Interlocked.Increment(ref asked) < answering)
                {
                    await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                }

                return new GetObjectResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    ContentLength = 3,
                    ResponseStream = new MemoryStream([1, 2, 3]),
                };
            });
        var store = new S3ObjectStore(
            new ObjectStoreOptions
            {
                Enabled = true,
                Bucket = "media",
                LookupTimeout = TimeSpan.FromSeconds(2),
            },
            _s3
        );

        (await store.Get(Key)).Should().Equal(1, 2, 3);
        asked.Should().Be(2);

        // A bucket that answers neither request is still given up on at the limit.
        asked = 0;
        answering = int.MaxValue;
        var unanswered = () => store.Get(Key);
        (await unanswered.Should().ThrowAsync<IOException>()).WithMessage(
            "*did not answer within*"
        );
        asked.Should().Be(2);
    }

    [Fact(Timeout = 30_000)]
    public async Task ADownloadThatStopsSendingBytes_FailsInsteadOfWaitingForever()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new GetObjectResponse
            {
                HttpStatusCode = HttpStatusCode.PartialContent,
                ContentLength = ObjectReadStream.FirstWindow,
                ContentRange = $"bytes 0-{ObjectReadStream.FirstWindow - 1}/17026572",
                ResponseStream = new SilentBody(),
            });
        var store = new S3ObjectStore(
            new ObjectStoreOptions
            {
                Enabled = true,
                Bucket = "media",
                RequestTimeout = TimeSpan.FromMilliseconds(50),
            },
            _s3
        )
        {
            StallTimeout = TimeSpan.FromMilliseconds(50),
        };

        await using var stream = await store.OpenRead(Key);
        var read = async () => await stream.ReadAsync(new byte[16]);
        var whole = () => store.Get(Key);

        (await read.Should().ThrowAsync<IOException>()).WithMessage("The download stalled.");
        (await whole.Should().ThrowAsync<IOException>()).WithMessage("*did not finish in time.");
    }

    // Taking the window for the whole object would hand out a cut-off file as complete.
    [Fact]
    public async Task OpenRead_WhenAPartialReplyDoesNotSayHowLongTheObjectIs_LooksTheLengthUp()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new GetObjectResponse
                {
                    HttpStatusCode = HttpStatusCode.PartialContent,
                    ContentLength = ObjectReadStream.FirstWindow,
                    ContentRange = $"bytes 0-{ObjectReadStream.FirstWindow - 1}/*",
                    ResponseStream = new MemoryStream(new byte[ObjectReadStream.FirstWindow]),
                }
            );
        _s3.GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new GetObjectMetadataResponse { ContentLength = 17026572 });

        await using var stream = await _store.OpenRead(Key);

        stream.Length.Should().Be(17026572);
    }

    // The open download holds a connection: it is released when the length cannot be learned.
    [Fact]
    public async Task OpenRead_WhenTheLengthLookupFailsOrFindsNothing_ReleasesTheDownload()
    {
        var bodies = new List<TrackedBody>();
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                bodies.Add(new TrackedBody());
                return new GetObjectResponse
                {
                    HttpStatusCode = HttpStatusCode.PartialContent,
                    ContentLength = ObjectReadStream.FirstWindow,
                    ResponseStream = bodies[^1],
                };
            });
        _s3.GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<GetObjectMetadataResponse>>(
                _ => throw Status(HttpStatusCode.InternalServerError),
                _ => throw Status(HttpStatusCode.NotFound)
            );

        var failed = () => _store.OpenRead(Key);
        var missing = () => _store.OpenRead(Key);

        (await failed.Should().ThrowAsync<IOException>())
            .Which.Should()
            .NotBeOfType<FileNotFoundException>();
        await missing.Should().ThrowAsync<FileNotFoundException>();
        bodies.Should().HaveCount(2).And.OnlyContain(body => body.Released);
    }

    // A service that ignores the range sends the whole object, whose length is the reply's own.
    [Fact]
    public async Task OpenRead_WhenTheServiceIgnoresTheRange_HoldsTheWholeObject()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new GetObjectResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    ContentLength = 3,
                    ResponseStream = new MemoryStream([7, 8, 9]),
                }
            );

        await using var stream = await _store.OpenRead(Key);

        stream.Length.Should().Be(3);
        await _s3.DidNotReceive()
            .GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task OpenRead_AsksForTheFirstWindow_AndTakesTheLengthFromItsReply()
    {
        var content = new byte[] { 1, 2, 3, 4, 5 };
        GetObjectRequest sent = null;
        _s3.GetObjectAsync(Arg.Do<GetObjectRequest>(r => sent = r), Arg.Any<CancellationToken>())
            .Returns(
                new GetObjectResponse
                {
                    ContentLength = content.Length,
                    ContentRange = "bytes 0-4/5",
                    ResponseStream = new MemoryStream(content),
                }
            );

        await using var stream = await _store.OpenRead(Key);
        using var read = new MemoryStream();
        await stream.CopyToAsync(read);

        sent.Key.Should().Be("store/" + Key);
        sent.ByteRange.Start.Should().Be(0);
        sent.ByteRange.End.Should().Be(ObjectReadStream.FirstWindow - 1);
        stream.Length.Should().Be(5);
        stream.CanSeek.Should().BeTrue();
        read.ToArray().Should().Equal(content);

        // The first window held the whole object, so a seek costs no further request.
        stream.Seek(3, SeekOrigin.Begin);
        stream.ReadByte().Should().Be(4);
        await _s3.Received(1)
            .GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>());
    }

    // An object larger than the window reports its whole length, not the window's.
    [Fact]
    public async Task OpenRead_OfALargeObject_ReportsTheWholeLength()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new GetObjectResponse
                {
                    ContentLength = ObjectReadStream.FirstWindow,
                    ContentRange = $"bytes 0-{ObjectReadStream.FirstWindow - 1}/17026572",
                    ResponseStream = new MemoryStream(new byte[ObjectReadStream.FirstWindow]),
                }
            );

        await using var stream = await _store.OpenRead(Key);

        stream.Length.Should().Be(17026572);
    }

    // An empty object has no first byte to ask for; the service refuses the range.
    [Fact]
    public async Task OpenRead_OfAnEmptyObject_IsAnEmptyStream()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(Status(HttpStatusCode.RequestedRangeNotSatisfiable));

        await using var stream = await _store.OpenRead(Key);

        stream.Length.Should().Be(0);
    }

    // One signed request with the payload's own hash: the form every S3-compatible service takes.
    [Fact]
    public async Task Put_SendsOneUnchunkedSignedUpload()
    {
        PutObjectRequest sent = null;
        _s3.PutObjectAsync(Arg.Do<PutObjectRequest>(r => sent = r), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse());

        await _store.Put(Key, [1, 2, 3]);

        sent.BucketName.Should().Be("media");
        sent.Key.Should().Be("store/" + Key);
        sent.UseChunkEncoding.Should().BeFalse();
        sent.DisablePayloadSigning.Should().BeFalse();
    }

    // On a bucket without versions the removal would destroy the bytes, so it is never sent.
    [Theory]
    [InlineData("Off")]
    [InlineData("Suspended")]
    public async Task Trash_OnABucketThatKeepsNoVersions_Refuses(string status)
    {
        BucketVersioning(VersionStatus.FindValue(status));

        var trash = () => _store.Trash(Key);

        await trash.Should().ThrowAsync<InvalidOperationException>();
        await _s3.DidNotReceive()
            .DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>());
    }

    // Naming no version leaves a removal marker on top of the bytes.
    [Fact]
    public async Task Trash_OnAVersionedBucket_RemovesWithoutNamingAVersion()
    {
        BucketVersioning(VersionStatus.Enabled);

        await _store.Trash(Key);

        await _s3.Received(1)
            .DeleteObjectAsync(
                Arg.Is<DeleteObjectRequest>(r =>
                    r.Key == "store/" + Key && r.BucketName == "media" && r.VersionId == null
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Restore_LiftsEachRemovalUntilTheBytesAreOnTop()
    {
        var fullKey = "store/" + Key;
        _s3.ListVersionsAsync(Arg.Any<ListVersionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new ListVersionsResponse
                {
                    Versions =
                    [
                        Version(fullKey, "removal-2", latest: true, removal: true),
                        Version(fullKey, "removal-1", latest: false, removal: true),
                        Version(fullKey, "bytes", latest: false, removal: false),
                    ],
                },
                new ListVersionsResponse
                {
                    Versions =
                    [
                        Version(fullKey, "removal-1", latest: true, removal: true),
                        Version(fullKey, "bytes", latest: false, removal: false),
                    ],
                },
                new ListVersionsResponse
                {
                    Versions = [Version(fullKey, "bytes", latest: true, removal: false)],
                }
            );
        var removed = new List<string>();
        _s3.DeleteObjectAsync(
                Arg.Do<DeleteObjectRequest>(r => removed.Add(r.VersionId)),
                Arg.Any<CancellationToken>()
            )
            .Returns(new DeleteObjectResponse());

        (await _store.Restore(Key)).Should().BeTrue();

        removed.Should().Equal("removal-2", "removal-1");
    }

    [Fact]
    public async Task Restore_OfAKeyWithNoVersionLeft_IsFalse_AndOfALiveOneRemovesNothing()
    {
        _s3.ListVersionsAsync(
                Arg.Is<ListVersionsRequest>(r => r.Prefix == "store/gone"),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListVersionsResponse
                {
                    // Another key that merely starts with the asked one is not it.
                    Versions = [Version("store/gone-other", "v", latest: true, removal: true)],
                }
            );
        _s3.ListVersionsAsync(
                Arg.Is<ListVersionsRequest>(r => r.Prefix == "store/" + Key),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListVersionsResponse
                {
                    Versions = [Version("store/" + Key, "bytes", latest: true, removal: false)],
                }
            );

        (await _store.Restore("gone")).Should().BeFalse();
        (await _store.Restore(Key)).Should().BeTrue();

        await _s3.DidNotReceive()
            .DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListWithTrashed_GivesEachKeysNewestState_AcrossPages_FromAfterAKey()
    {
        var requests = new List<(string KeyMarker, string VersionIdMarker, string Prefix)>();
        _s3.ListVersionsAsync(
                Arg.Do<ListVersionsRequest>(r =>
                    requests.Add((r.KeyMarker, r.VersionIdMarker, r.Prefix))
                ),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListVersionsResponse
                {
                    IsTruncated = true,
                    NextKeyMarker = "store/b",
                    NextVersionIdMarker = "b-old",
                    Versions =
                    [
                        Version("store/b", "b-removal", latest: true, removal: true),
                        Version("store/b", "b-old", latest: false, removal: false),
                    ],
                },
                new ListVersionsResponse
                {
                    IsTruncated = false,
                    Versions =
                    [
                        Version("store/b", "b-older", latest: false, removal: false),
                        Version("store/c", "c-bytes", latest: true, removal: false),
                    ],
                }
            );

        var listed = new List<StoredObject>();
        await foreach (var entry in _store.ListWithTrashed("blob/", startAfter: "a"))
        {
            listed.Add(entry);
        }

        listed.Select(e => (e.Key, e.Trashed)).Should().Equal(("b", true), ("c", false));
        listed[1].Length.Should().Be(7);
        requests
            .Should()
            .Equal(("store/a", null, "store/blob/"), ("store/b", "b-old", "store/blob/"));
    }

    // The sweep spares what was written inside its grace window; an entry with no time must
    // read as new, never as old enough to remove.
    [Fact]
    public async Task ListWithTrashed_AnEntryWithNoTime_ReadsAsJustWritten()
    {
        _s3.ListVersionsAsync(Arg.Any<ListVersionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new ListVersionsResponse
                {
                    IsTruncated = false,
                    Versions = [new S3ObjectVersion { Key = "store/a", IsLatest = true }],
                }
            );

        var listed = new List<StoredObject>();
        await foreach (var entry in _store.ListWithTrashed(null))
        {
            listed.Add(entry);
        }

        listed
            .Should()
            .ContainSingle()
            .Which.LastModifiedUtc.Should()
            .BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task List_PagesThroughTheLiveObjects_FromAfterAKey()
    {
        var requests = new List<(string StartAfter, string Token, string Prefix)>();
        _s3.ListObjectsV2Async(
                Arg.Do<ListObjectsV2Request>(r =>
                    requests.Add((r.StartAfter, r.ContinuationToken, r.Prefix))
                ),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListObjectsV2Response
                {
                    IsTruncated = true,
                    NextContinuationToken = "more",
                    S3Objects = [new S3Object { Key = "store/blob/b", Size = 3 }],
                },
                new ListObjectsV2Response
                {
                    IsTruncated = false,
                    S3Objects = [new S3Object { Key = "store/blob/c", Size = 4 }],
                }
            );

        var listed = new List<StoredObject>();
        await foreach (var entry in _store.List("blob/", startAfter: "blob/a"))
        {
            listed.Add(entry);
        }

        listed.Select(e => (e.Key, e.Length)).Should().Equal(("blob/b", 3L), ("blob/c", 4L));
        requests
            .Should()
            .Equal(("store/blob/a", null, "store/blob/"), ("store/blob/a", "more", "store/blob/"));
    }

    [Fact]
    public async Task AStoreThatIsNotConfigured_SaysSoOnFirstUse()
    {
        var store = new S3ObjectStore(new ObjectStoreOptions { Enabled = true, Bucket = "media" });

        var length = () => store.Length(Key);

        (await length.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*FileStorage:ObjectStore is not configured*"
        );
    }
}
