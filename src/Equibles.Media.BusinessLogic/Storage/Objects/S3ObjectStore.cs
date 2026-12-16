using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Equibles.Media.BusinessLogic.Storage.Objects;

/// <summary>
/// The bucket named by "FileStorage:ObjectStore", on any S3-compatible service. One client
/// serves the whole process (it pools its connections), so the store is a singleton.
/// </summary>
[Service(ServiceLifetime.Singleton, typeof(IObjectStore))]
public sealed partial class S3ObjectStore : IObjectStore, IDisposable
{
    private const int MaxStackedRemovals = 16;

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex Md5Tag();

    // A body read that receives nothing for this long has stalled.
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromMinutes(2);

    private readonly ObjectStoreOptions _options;
    private readonly Lazy<IAmazonS3> _client;

    public S3ObjectStore(IOptions<FileStorageOptions> options)
        : this(options.Value.ObjectStore ?? new ObjectStoreOptions()) { }

    internal S3ObjectStore(ObjectStoreOptions options)
    {
        _options = options;
        _client = new Lazy<IAmazonS3>(CreateClient);
    }

    internal S3ObjectStore(ObjectStoreOptions options, IAmazonS3 client)
    {
        _options = options;
        _client = new Lazy<IAmazonS3>(client);
    }

    public async Task<long?> Length(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var metadata = await Quick(
                token =>
                    _client.Value.GetObjectMetadataAsync(
                        new GetObjectMetadataRequest { BucketName = Bucket(), Key = FullKey(key) },
                        token
                    ),
                cancellationToken
            );
            return metadata.ContentLength;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<bool> Holds(
        string key,
        byte[] content,
        CancellationToken cancellationToken = default
    )
    {
        GetObjectMetadataResponse metadata;
        try
        {
            metadata = await Quick(
                token =>
                    _client.Value.GetObjectMetadataAsync(
                        new GetObjectMetadataRequest { BucketName = Bucket(), Key = FullKey(key) },
                        token
                    ),
                cancellationToken
            );
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        if (metadata.ContentLength != content.LongLength)
        {
            return false;
        }

        // An object uploaded in one request carries the MD5 of its bytes as its ETag, which
        // tells a same-length damaged copy from the content. One uploaded in parts carries
        // something else, and one encrypted under a managed or customer key carries a tag that
        // looks like an MD5 and is not: for those only the length is known.
        var tag = metadata.ETag?.Trim('"');
        return tag == null
            || !Md5Tag().IsMatch(tag)
            || !TagIsContentHash(metadata)
            || tag == Convert.ToHexStringLower(MD5.HashData(content));
    }

    private static bool TagIsContentHash(GetObjectMetadataResponse metadata)
    {
        // The service's own key (AES256) leaves the tag alone; an unset method reads as empty.
        return metadata.ServerSideEncryptionMethod?.Value is not ("aws:kms" or "aws:kms:dsse")
            && string.IsNullOrEmpty(metadata.ServerSideEncryptionCustomerMethod?.Value);
    }

    public async Task<byte[]> Get(string key, CancellationToken cancellationToken = default)
    {
        using var response = await Download(key, range: null, cancellationToken);
        return await ReadBody(response, key, cancellationToken);
    }

    private async Task<byte[]> ReadBody(
        GetObjectResponse response,
        string key,
        CancellationToken cancellationToken
    )
    {
        var content = new byte[response.ContentLength];

        // The client's timeout ends once the reply's headers arrive, so the body gets its own.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.RequestTimeout);
        try
        {
            await response.ResponseStream.ReadExactlyAsync(content, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"The download of {key} did not finish in time.");
        }

        return content;
    }

    public async Task<Stream> OpenRead(string key, CancellationToken cancellationToken = default)
    {
        // The first window's reply also carries the object's length, so a small object costs one
        // request and no separate length lookup.
        GetObjectResponse first;
        try
        {
            first = await Download(key, (0, ObjectReadStream.FirstWindow), cancellationToken);
        }
        catch (AmazonS3Exception ex)
            when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // An empty object has no first byte to ask for.
            return new MemoryStream([], writable: false);
        }

        long total;
        if (TotalLength(first) is { } stated)
        {
            total = stated;
        }
        else if (first.HttpStatusCode != HttpStatusCode.PartialContent)
        {
            // A service that ignored the range sent the whole object.
            total = first.ContentLength;
        }
        else
        {
            // A partial reply that does not say how long the object is: taking the window for
            // the whole object would hand out a cut-off file as complete.
            long? looked;
            try
            {
                looked = await Length(key, cancellationToken);
            }
            catch
            {
                first.Dispose();
                throw;
            }

            if (looked == null)
            {
                first.Dispose();
                throw new FileNotFoundException($"The bucket holds no object under {key}.", key);
            }

            total = looked.Value;
        }

        if (first.ContentLength == total)
        {
            // The first window is the whole object: hold it, so seeks cost no further request.
            using (first)
            {
                return new MemoryStream(
                    await ReadBody(first, key, cancellationToken),
                    writable: false
                );
            }
        }

        return new ObjectReadStream(
            total,
            new ResponseBody(first, StallTimeout),
            first.ContentLength,
            async (from, count, ct) =>
                new ResponseBody(await Download(key, (from, count), ct), StallTimeout)
        );
    }

    public async Task Put(string key, byte[] content, CancellationToken cancellationToken = default)
    {
        using var body = new MemoryStream(content, writable: false);
        try
        {
            await _client.Value.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = Bucket(),
                    Key = FullKey(key),
                    InputStream = body,
                    AutoCloseStream = false,
                    // One signed request whose SHA-256 the service checks against the bytes it
                    // received: an upload damaged on the way is refused, and every S3-compatible
                    // service accepts it (chunked and trailing-checksum uploads are not universal).
                    UseChunkEncoding = false,
                    DisablePayloadSigning = false,
                },
                cancellationToken
            );
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            throw StoreFailure(ex);
        }
    }

    public async Task<bool> KeepsVersions(CancellationToken cancellationToken = default)
    {
        var versioning = await Quick(
            token =>
                _client.Value.GetBucketVersioningAsync(
                    new GetBucketVersioningRequest { BucketName = Bucket() },
                    token
                ),
            cancellationToken
        );
        return versioning.VersioningConfig?.Status == VersionStatus.Enabled;
    }

    public async Task Trash(string key, CancellationToken cancellationToken = default)
    {
        // Without versions the request below would destroy the bytes, so it is never sent on
        // the strength of an old answer.
        if (!await KeepsVersions(cancellationToken))
        {
            throw new InvalidOperationException(
                $"Bucket {Bucket()} keeps no versions; refusing to remove {key} for good."
            );
        }

        // Naming no version leaves a removal marker on top of the bytes.
        await Quick(
            token =>
                _client.Value.DeleteObjectAsync(
                    new DeleteObjectRequest { BucketName = Bucket(), Key = FullKey(key) },
                    token
                ),
            cancellationToken
        );
    }

    public async Task<bool> Restore(string key, CancellationToken cancellationToken = default)
    {
        // A key trashed more than once carries one marker per removal; each pass lifts the top one.
        for (var lifted = 0; lifted < MaxStackedRemovals; lifted++)
        {
            var newest = await NewestVersion(key, cancellationToken);
            if (newest is not { } top)
            {
                return false;
            }

            if (!top.IsDeleteMarker)
            {
                return true;
            }

            // Naming the marker's own version removes the marker, not the bytes under it.
            await Quick(
                token =>
                    _client.Value.DeleteObjectAsync(
                        new DeleteObjectRequest
                        {
                            BucketName = Bucket(),
                            Key = FullKey(key),
                            VersionId = top.VersionId,
                        },
                        token
                    ),
                cancellationToken
            );
        }

        return false;
    }

    public async IAsyncEnumerable<StoredObject> List(
        string prefix,
        string startAfter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var keyPrefix = _options.KeyPrefix ?? string.Empty;
        var request = new ListObjectsV2Request
        {
            BucketName = Bucket(),
            Prefix = FullKey(prefix ?? string.Empty),
            StartAfter = string.IsNullOrEmpty(startAfter) ? null : FullKey(startAfter),
        };
        ListObjectsV2Response page;
        do
        {
            page = await Quick(
                token => _client.Value.ListObjectsV2Async(request, token),
                cancellationToken
            );
            foreach (var entry in page.S3Objects ?? [])
            {
                yield return new StoredObject(
                    entry.Key[keyPrefix.Length..],
                    entry.Size ?? 0,
                    Modified(entry.LastModified)
                );
            }

            request.ContinuationToken = page.NextContinuationToken;
        } while (page.IsTruncated == true);
    }

    public async IAsyncEnumerable<StoredObject> ListWithTrashed(
        string prefix,
        string startAfter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var keyPrefix = _options.KeyPrefix ?? string.Empty;
        var request = new ListVersionsRequest
        {
            BucketName = Bucket(),
            Prefix = FullKey(prefix ?? string.Empty),
            // A key marker alone starts at the first key after it, whatever versions it has.
            KeyMarker = string.IsNullOrEmpty(startAfter) ? null : FullKey(startAfter),
        };
        ListVersionsResponse page;
        do
        {
            page = await Quick(
                token => _client.Value.ListVersionsAsync(request, token),
                cancellationToken
            );
            foreach (
                var version in (page.Versions ?? []).Where(version => version.IsLatest == true)
            )
            {
                yield return new StoredObject(
                    version.Key[keyPrefix.Length..],
                    version.Size ?? 0,
                    Modified(version.LastModified),
                    Trashed: version.IsDeleteMarker == true
                );
            }

            request.KeyMarker = page.NextKeyMarker;
            request.VersionIdMarker = page.NextVersionIdMarker;
        } while (page.IsTruncated == true);
    }

    public void Dispose()
    {
        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }

    private async Task<(string VersionId, bool IsDeleteMarker)?> NewestVersion(
        string key,
        CancellationToken cancellationToken
    )
    {
        var fullKey = FullKey(key);
        var request = new ListVersionsRequest { BucketName = Bucket(), Prefix = fullKey };
        ListVersionsResponse page;
        do
        {
            page = await Quick(
                token => _client.Value.ListVersionsAsync(request, token),
                cancellationToken
            );
            foreach (var version in page.Versions ?? [])
            {
                if (version.Key == fullKey && version.IsLatest == true)
                {
                    return (version.VersionId, version.IsDeleteMarker == true);
                }
            }

            request.KeyMarker = page.NextKeyMarker;
            request.VersionIdMarker = page.NextVersionIdMarker;
        } while (page.IsTruncated == true);

        return null;
    }

    private async Task<GetObjectResponse> Download(
        string key,
        (long From, long Count)? range,
        CancellationToken cancellationToken
    )
    {
        var request = new GetObjectRequest { BucketName = Bucket(), Key = FullKey(key) };
        if (range is { } window)
        {
            request.ByteRange = new ByteRange(window.From, window.From + window.Count - 1);
        }

        try
        {
            // The limit covers the wait for the reply's headers; the body is read after it.
            return await Quick(
                token =>
                    AskedTwice(attempt => _client.Value.GetObjectAsync(request, attempt), token),
                cancellationToken
            );
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // What a read of a missing file throws, so callers treat both stores alike. A
            // missing bucket never reaches here (it is a store failure): a caller that
            // re-fetches a lost file must not do so for every file at once.
            throw new FileNotFoundException($"The bucket holds no object under {key}.", key, ex);
        }
    }

    // The client's own timeout is sized for the largest upload, and a save inside a web request
    // must not wait that long on a service that stopped answering.
    private async Task<T> Quick<T>(
        Func<CancellationToken, Task<T>> request,
        CancellationToken cancellationToken
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_options.LookupTimeout);
        try
        {
            return await request(limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException(
                $"Bucket {Bucket()} did not answer within {_options.LookupTimeout.TotalSeconds:0} seconds."
            );
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            throw StoreFailure(ex);
        }
    }

    // A request can go unanswered while the bucket serves every other one (a page waited the whole
    // limit for one file on 2026-12-16), so a read is given up after a quarter of the limit and asked
    // once more with the rest. Only for reads: a write asked twice could be done twice.
    private async Task<T> AskedTwice<T>(
        Func<CancellationToken, Task<T>> read,
        CancellationToken limit
    )
    {
        using (var first = CancellationTokenSource.CreateLinkedTokenSource(limit))
        {
            first.CancelAfter(_options.LookupTimeout / 4);
            try
            {
                return await read(first.Token);
            }
            catch (OperationCanceledException) when (!limit.IsCancellationRequested)
            {
                // Only the first attempt's share ran out: ask again below.
            }
        }

        return await read(limit);
    }

    // A bucket that refuses, fails or cannot be reached is the store being away, which on disk
    // is an IOException: code written for one store then handles the other, an outage check
    // that asks "was this the store?" included. A missing object and an unsatisfiable range are
    // answers, not failures, and stay for the callers that read them; a missing bucket is a
    // broken setting and never a missing file.
    private static bool IsStoreFailure(Exception exception) =>
        exception switch
        {
            AmazonS3Exception refused => refused.ErrorCode == "NoSuchBucket"
                || refused.StatusCode
                    is not (HttpStatusCode.NotFound or HttpStatusCode.RequestedRangeNotSatisfiable),
            AmazonServiceException or AmazonClientException or HttpRequestException => true,
            _ => false,
        };

    private IOException StoreFailure(Exception cause) =>
        new($"Bucket {Bucket()} failed the request: {cause.Message}", cause);

    // A listing entry with no time is treated as just written, so the grace window protects it.
    private static DateTime Modified(DateTime? listed) =>
        listed?.ToUniversalTime() ?? DateTime.UtcNow;

    // "bytes 0-1048575/17026572": the number after the slash is the whole object's length.
    // Null when the reply does not state it.
    private static long? TotalLength(GetObjectResponse response)
    {
        var range = response.ContentRange;
        var slash = range?.LastIndexOf('/') ?? -1;
        return slash >= 0 && long.TryParse(range.AsSpan(slash + 1), out var total) ? total : null;
    }

    private IAmazonS3 CreateClient()
    {
        if (
            !_options.Enabled
            || string.IsNullOrEmpty(_options.Bucket)
            || string.IsNullOrEmpty(_options.AccessKey)
            || string.IsNullOrEmpty(_options.SecretKey)
            || (string.IsNullOrEmpty(_options.ServiceUrl) && string.IsNullOrEmpty(_options.Region))
        )
        {
            throw new InvalidOperationException(
                "FileStorage:ObjectStore is not configured; it needs Enabled, Bucket, AccessKey, SecretKey and a ServiceUrl or Region."
            );
        }

        var config = new AmazonS3Config
        {
            ForcePathStyle = _options.ForcePathStyle,
            Timeout = _options.RequestTimeout,
            // Only the checksums a request requires: the newer default adds a trailing checksum
            // to every upload, which many S3-compatible services refuse.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (string.IsNullOrEmpty(_options.ServiceUrl))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(_options.Region);
        }
        else
        {
            config.ServiceURL = _options.ServiceUrl;
            config.AuthenticationRegion = _options.Region;
        }

        return new AmazonS3Client(
            new BasicAWSCredentials(_options.AccessKey, _options.SecretKey),
            config
        );
    }

    private string Bucket() => _options.Bucket;

    private string FullKey(string key) => (_options.KeyPrefix ?? string.Empty) + key;

    /// <summary>A download's body that releases its response, and so its connection, when closed.</summary>
    private sealed class ResponseBody(GetObjectResponse response, TimeSpan stallTimeout) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        // A connection that stalls mid-body never fails by itself, and nothing else bounds a
        // read of the body, so each read gives up after a while without bytes.
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stall.CancelAfter(stallTimeout);
            try
            {
                return await response.ResponseStream.ReadAsync(buffer, stall.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("The download stalled.");
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
