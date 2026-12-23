using System.Text;
using Equibles.Media.BusinessLogic.Configuration;
using Equibles.Media.BusinessLogic.Storage;
using Equibles.Media.Data.Models;
using Equibles.TestSupport;
using Microsoft.Extensions.Options;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.UnitTests.Media;

/// <summary>
/// The content-addressed store kept in a bucket: an object's key is the row's RelativePath and
/// its bytes are what the disk store would hold, an upload happens before the save returns, and
/// no root on disk is needed or touched (none is configured here).
/// </summary>
public class FileSystemFileStorageProviderBucketTests
{
    private readonly FakeObjectStore _bucket = new();

    private FileSystemFileStorageProvider Provider(bool compressText = false, int uploads = 8) =>
        new(
            Options.Create(
                new FileStorageOptions
                {
                    Enabled = true,
                    CompressTextFiles = compressText,
                    ObjectStore = new ObjectStoreOptions
                    {
                        Enabled = true,
                        MaxConcurrentUploads = uploads,
                    },
                }
            ),
            _bucket
        );

    [Fact]
    public async Task Save_UploadsTheBytesUnderTheirContentPath_AndReadsThemBack()
    {
        var provider = Provider();
        var file = new File { ContentType = "application/pdf" };
        var content = Encoding.UTF8.GetBytes("bucket payload");

        await provider.Save(file, content, FileStorageTiers.Blob);

        var hash = ContentAddressedPath.ComputeSha256Hex(content);
        file.StorageProvider.Should().Be(StorageProvider.FileSystem);
        file.RelativePath.Should().Be(ContentAddressedPath.Build(FileStorageTiers.Blob, hash));
        file.ContentHash.Should().Be("sha256:" + hash);
        file.Size.Should().Be(content.Length);
        (await _bucket.Get(file.RelativePath)).Should().Equal(content);
        (await provider.GetContent(file)).Should().Equal(content);
        await using var stream = await provider.OpenRead(file);
        using var read = new MemoryStream();
        await stream.CopyToAsync(read);
        read.ToArray().Should().Equal(content);
    }

    // The bucket was filled from a copy of the disk store, so a compressed text file must be
    // stored in the same encoding the disk store uses, under the hash of those stored bytes.
    [Fact]
    public async Task Save_CompressedText_StoresTheGzipBytes_AndReadsTheOriginal()
    {
        var provider = Provider(compressText: true);
        var file = new File { ContentType = "text/plain" };
        var content = Encoding.UTF8.GetBytes(new string('a', 4000));

        await provider.Save(file, content, FileStorageTiers.Blob);

        file.StorageProvider.Should().Be(StorageProvider.FileSystemGzip);
        var stored = await _bucket.Get(file.RelativePath);
        stored.Length.Should().BeLessThan(content.Length);
        file.ContentHash.Should().Be("sha256:" + ContentAddressedPath.ComputeSha256Hex(stored));
        (await provider.GetContent(file)).Should().Equal(content);
        await using var stream = await provider.OpenRead(file);
        stream.Length.Should().Be(content.Length);
    }

    // With versions kept, a second upload of the same bytes would only add a version.
    [Fact]
    public async Task Save_ContentTheBucketAlreadyHolds_UploadsNothing()
    {
        var provider = Provider();
        var content = Encoding.UTF8.GetBytes("stored once");

        await provider.Save(new File(), content, FileStorageTiers.Blob);
        await provider.Save(new File(), content, FileStorageTiers.Blob);

        _bucket.Puts.Should().ContainSingle();
    }

    // A bucket filled from a copy of a disk can carry a file a crash had left zero-filled there;
    // the next save of that content repairs it instead of adopting it.
    [Fact]
    public async Task Save_OverADamagedObjectOfTheSameLength_ReplacesIt()
    {
        var provider = Provider();
        var content = Encoding.UTF8.GetBytes("the real bytes");
        var key = ContentAddressedPath.Build(
            FileStorageTiers.Blob,
            ContentAddressedPath.ComputeSha256Hex(content)
        );
        _bucket.Seed(key, new byte[content.Length], DateTime.UtcNow);

        var file = new File();
        await provider.Save(file, content, FileStorageTiers.Blob);

        (await provider.GetContent(file)).Should().Equal(content);
    }

    // A save that finds its blob trashed must leave a row that reads, so it uploads afresh.
    [Fact]
    public async Task Save_ContentTheSweepTrashed_UploadsItAgain()
    {
        var provider = Provider();
        var content = Encoding.UTF8.GetBytes("came back");
        var first = new File();
        await provider.Save(first, content, FileStorageTiers.Blob);
        await _bucket.Trash(first.RelativePath);

        var second = new File();
        await provider.Save(second, content, FileStorageTiers.Blob);

        (await provider.GetContent(second)).Should().Equal(content);
    }

    // Blob before row: a save whose upload failed must not return, so no row is committed.
    [Fact]
    public async Task Save_WhenTheUploadFails_Throws()
    {
        _bucket.BeforePut = _ => throw new IOException("bucket unreachable");

        var save = () => Provider().Save(new File(), [1, 2, 3], FileStorageTiers.Blob);

        await save.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task GetContent_OfAnObjectTheBucketLacks_ThrowsFileNotFound()
    {
        var file = new File
        {
            StorageProvider = StorageProvider.FileSystem,
            RelativePath = ContentAddressedPath.Build(FileStorageTiers.Blob, new string('a', 64)),
        };

        var read = () => Provider().GetContent(file);

        await read.Should().ThrowAsync<FileNotFoundException>();
    }

    // A batch keeps its caller moving while it uploads, a few blobs at a time so memory stays
    // bounded, and the barrier returns only once every one of them is stored.
    [Fact]
    public async Task WriteBuffered_UploadsAFewAtATime_AndSyncStoreWaitsForThemAll()
    {
        var inFlight = 0;
        var most = 0;
        _bucket.BeforePut = async _ =>
        {
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref most, now);
            await Task.Delay(40);
            Interlocked.Decrement(ref inFlight);
        };
        var provider = Provider(uploads: 3);

        var stamps = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            var (relativePath, _) = await provider.WriteBuffered(
                Encoding.UTF8.GetBytes("blob " + i),
                FileStorageTiers.Blob
            );
            stamps.Add(relativePath);
        }

        provider.SyncStore();

        most.Should().BeInRange(2, 3);
        stamps.Should().OnlyContain(path => _bucket.IsLive(path));
        _bucket.Puts.Should().HaveCount(12);
    }

    [Fact]
    public async Task WriteBuffered_TheSameContentTwiceInABatch_UploadsItOnce()
    {
        var provider = Provider();
        var content = Encoding.UTF8.GetBytes("twice");

        var first = await provider.WriteBuffered(content, FileStorageTiers.Blob);
        var second = await provider.WriteBuffered(content, FileStorageTiers.Blob);
        provider.SyncStore();

        second.Should().Be(first);
        _bucket.Puts.Should().ContainSingle();
    }

    // The bulk migration writes a batch's blobs in parallel, and two rows of one batch can hold
    // the same bytes: both must wait on the one upload, never start a second.
    [Fact]
    public async Task WriteBuffered_TheSameContentInParallel_UploadsItOnce()
    {
        var provider = Provider(uploads: 2);
        var content = Encoding.UTF8.GetBytes("in parallel");
        var release = new TaskCompletionSource();
        _bucket.BeforePut = _ => release.Task;

        var writes = Enumerable
            .Range(0, 6)
            .Select(_ => Task.Run(() => provider.WriteBuffered(content, FileStorageTiers.Blob)))
            .ToArray();
        var stamps = await Task.WhenAll(writes);
        release.SetResult();
        provider.SyncStore();

        stamps.Distinct().Should().ContainSingle();
        _bucket.Puts.Should().ContainSingle();
    }

    // The barrier is what a batch's rows wait on, so a blob the bucket did not take stops them.
    [Fact]
    public async Task SyncStore_WhenAnUploadOfTheBatchFailed_Throws()
    {
        var provider = Provider();
        await provider.WriteBuffered(Encoding.UTF8.GetBytes("stored"), FileStorageTiers.Blob);
        provider.SyncStore();
        _bucket.BeforePut = _ => throw new IOException("bucket unreachable");
        await provider.WriteBuffered(Encoding.UTF8.GetBytes("lost"), FileStorageTiers.Blob);

        var sync = () => provider.SyncStore();

        sync.Should().Throw<IOException>();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value)
        {
            Interlocked.CompareExchange(ref target, value, seen);
        }
    }
}
