using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic.Configuration;
using Equibles.Media.BusinessLogic.Storage.Objects;
using Equibles.Media.Data.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.Media.BusinessLogic.Storage;

/// <summary>
/// Stores bytes on a content-addressed, sharded filesystem tree rooted at the configured
/// path: <c>&lt;root&gt;/&lt;tier&gt;/sha256/&lt;hash[0:2]&gt;/&lt;hash[2:4]&gt;/&lt;hash&gt;</c>. The path is a
/// pure function of the content (SHA-256), giving byte-level deduplication. Writes are
/// crash-safe via <see cref="DurableFileWriter"/> (temp → fsync → atomic rename → fsync dir),
/// and the File row is persisted by the caller afterwards (blob-before-row).
/// <para>
/// With "FileStorage:ObjectStore" enabled the same tree lives in a bucket instead: an object's
/// key is the row's RelativePath and its bytes are the file's, so rows written under either
/// setting read from a bucket that holds a copy of the root. An upload is durable and whole
/// once it returns, which stands in for the flush and rename steps.
/// </para>
/// </summary>
[Service(ServiceLifetime.Scoped)]
public class FileSystemFileStorageProvider : IFileStorageProvider, IDisposable
{
    private readonly FileStorageOptions _options;
    private readonly IObjectStore _objects;
    private readonly Lock _barrierLock = new();

    // Opened at a batch's first buffered write, so the barrier also reports writeback errors
    // from earlier in the batch.
    private FileSystemSyncHandle _barrier;

    // Content path → the temp holding this batch's unflushed bytes for it. Nothing else reads a
    // temp, so a failed or abandoned batch deletes them without touching a file another row uses.
    private readonly Dictionary<string, string> _unflushed = [];

    // Key → this batch's upload of it, started at the buffered write and awaited by SyncStore.
    private readonly Dictionary<string, Task> _uploads = [];
    private SemaphoreSlim _uploadSlots;

    public FileSystemFileStorageProvider(
        IOptions<FileStorageOptions> options,
        IObjectStore objects = null
    )
    {
        _options = options.Value;
        _objects = objects;
    }

    private bool InBucket => _options.ObjectStore?.Enabled == true;

    private IObjectStore Objects =>
        _objects
        ?? throw new InvalidOperationException(
            "FileStorage:ObjectStore is enabled but no object store is registered."
        );

    public StorageProvider Provider => StorageProvider.FileSystem;

    public async Task Save(File file, byte[] content, string tier)
    {
        var stored = Encode(file, content);
        var relativePath = Stamp(file, stored, tier);
        if (InBucket)
        {
            await UploadIfMissing(relativePath, stored);
            return;
        }

        var root = RequireRoot();
        await DurableFileWriter.WriteIfMissing(
            Path.Join(root, ContentAddressedPath.ToOsPath(relativePath)),
            stored,
            root
        );
    }

    /// <summary>
    /// Bulk-migration variant of <see cref="Save"/>: writes buffered (no per-file fsync).
    /// The caller MUST call <see cref="SyncStore"/> after the batch, before committing the
    /// database rows, so bytes are durable before any row points at them. The file appears at
    /// its path only once that flush succeeds.
    /// </summary>
    public async Task SaveBuffered(File file, byte[] content, string tier)
    {
        var stored = Encode(file, content);
        var stamp = await WriteBuffered(stored, tier);
        file.RelativePath = stamp.RelativePath;
        file.ContentHash = stamp.ContentHash;
        file.FileContent = null;
    }

    /// <summary>
    /// Entity-free buffered write for bulk migration: stages the bytes for their
    /// content-addressed path (no fsync — pair with <see cref="SyncStore"/>) and returns the
    /// values to stamp on the row later. Lets parallel workers write blobs without sharing a
    /// DbContext; the caller applies the row changes after the durability barrier. On a bucket
    /// the upload starts here, a few at a time, and <see cref="SyncStore"/> waits for the batch:
    /// the bytes are still being read after this returns, so the caller must leave
    /// <paramref name="content"/> unchanged until that call.
    /// </summary>
    public async Task<(string RelativePath, string ContentHash)> WriteBuffered(
        byte[] content,
        string tier
    )
    {
        var hashHex = ContentAddressedPath.ComputeSha256Hex(content);
        var relativePath = ContentAddressedPath.Build(tier, hashHex);
        var stamp = (relativePath, ContentAddressedPath.HashPrefix + hashHex);
        if (InBucket)
        {
            await StartUpload(relativePath, content);
            return stamp;
        }

        var root = RequireRoot();
        var fullPath = Path.Join(root, ContentAddressedPath.ToOsPath(relativePath));
        lock (_barrierLock)
        {
            if (_unflushed.ContainsKey(fullPath))
            {
                return stamp;
            }

            if (_barrier == null)
            {
                Directory.CreateDirectory(root);
                _barrier = FileSystemSyncHandle.Open(root);
            }
        }

        var tempPath = await DurableFileWriter.WriteTempIfMissing(fullPath, content);
        if (tempPath != null)
        {
            bool staged;
            lock (_barrierLock)
            {
                staged = _unflushed.TryAdd(fullPath, tempPath);
            }

            if (!staged)
            {
                DurableFileWriter.DeleteTemp(tempPath);
            }
        }

        return stamp;
    }

    /// <summary>
    /// Flushes the whole store's filesystem to stable storage (batch durability barrier), moves
    /// the batch's files into place and flushes their directory entries, and throws when any
    /// step fails, so no row commits over bytes the disk did not take.
    /// </summary>
    public void SyncStore()
    {
        if (InBucket)
        {
            // An upload that returned is durable, so the barrier is every upload having returned;
            // one that failed throws here and the caller commits no row of the batch.
            Task.WhenAll(TakeUploads()).GetAwaiter().GetResult();
            return;
        }

        var (barrier, unflushed) = TakeBatch();
        using (var data = barrier ?? FileSystemSyncHandle.Open(RequireRoot()))
        {
            try
            {
                Flush(data);
            }
            catch
            {
                Discard(unflushed);
                throw;
            }
        }

        if (unflushed.Count == 0)
        {
            return;
        }

        using var entries = FileSystemSyncHandle.Open(RequireRoot());
        var published = 0;
        try
        {
            foreach (var (fullPath, tempPath) in unflushed)
            {
                DurableFileWriter.Publish(tempPath, fullPath);
                published++;
            }
        }
        catch
        {
            Discard(unflushed.Skip(published).ToList());
            throw;
        }

        Flush(entries);
    }

    /// <summary>Flushes the store's filesystem through the batch's barrier descriptor.</summary>
    protected virtual void Flush(FileSystemSyncHandle barrier)
    {
        barrier.Sync();
    }

    public void Dispose()
    {
        var (barrier, unflushed) = TakeBatch();
        barrier?.Dispose();
        Discard(unflushed);

        // An abandoned batch's uploads finish on their own; an object no row names is one the
        // sweep retires. Their failures are read so none surfaces as an unobserved exception.
        foreach (var upload in TakeUploads())
        {
            _ = upload.ContinueWith(
                finished => _ = finished.Exception,
                TaskContinuationOptions.OnlyOnFaulted
            );
        }

        GC.SuppressFinalize(this);
    }

    // Uploading content the bucket holds would only add a version to a bucket that keeps them.
    // An object that is not this content (a damaged file a copy of a disk carried over) is
    // replaced, as the disk store replaces one.
    private async Task UploadIfMissing(string relativePath, byte[] stored)
    {
        if (await Objects.Holds(relativePath, stored))
        {
            return;
        }

        await Objects.Put(relativePath, stored);
    }

    // Waits for a free slot before starting, so a batch holds only that many blobs in memory
    // however fast its caller produces them.
    private async Task StartUpload(string relativePath, byte[] stored)
    {
        SemaphoreSlim slots;
        lock (_barrierLock)
        {
            if (_uploads.ContainsKey(relativePath))
            {
                return;
            }

            slots = _uploadSlots ??= new SemaphoreSlim(
                Math.Max(1, _options.ObjectStore.MaxConcurrentUploads)
            );
        }

        await slots.WaitAsync();
        lock (_barrierLock)
        {
            if (_uploads.ContainsKey(relativePath))
            {
                slots.Release();
                return;
            }

            _uploads[relativePath] = Task.Run(async () =>
            {
                try
                {
                    await UploadIfMissing(relativePath, stored);
                }
                finally
                {
                    slots.Release();
                }
            });
        }
    }

    private List<Task> TakeUploads()
    {
        lock (_barrierLock)
        {
            var uploads = _uploads.Values.ToList();
            _uploads.Clear();
            return uploads;
        }
    }

    private (FileSystemSyncHandle Barrier, List<KeyValuePair<string, string>> Unflushed) TakeBatch()
    {
        lock (_barrierLock)
        {
            var batch = (_barrier, _unflushed.ToList());
            _barrier = null;
            _unflushed.Clear();
            return batch;
        }
    }

    private static void Discard(List<KeyValuePair<string, string>> unflushed)
    {
        foreach (var (_, tempPath) in unflushed)
        {
            DurableFileWriter.DeleteTemp(tempPath);
        }
    }

    private static string Stamp(File file, byte[] content, string tier)
    {
        var hashHex = ContentAddressedPath.ComputeSha256Hex(content);
        var relativePath = ContentAddressedPath.Build(tier, hashHex);

        file.RelativePath = relativePath;
        file.ContentHash = ContentAddressedPath.HashPrefix + hashHex;
        file.FileContent = null;
        return relativePath;
    }

    private byte[] Encode(File file, byte[] content)
    {
        file.Size = content.LongLength;
        file.StorageProvider = StorageProvider.FileSystem;
        if (
            !_options.CompressTextFiles
            || !string.Equals(
                file.ContentType?.Split(';', 2)[0].Trim(),
                "text/plain",
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return content;
        }

        file.StorageProvider = StorageProvider.FileSystemGzip;
        if (content.Length == 0)
        {
            // GZipStream emits no member when no bytes were written. Store a valid empty
            // gzip member so every FileSystemGzip blob has the same interoperable format.
            return Convert.FromHexString("1F8B080000000000000303000000000000000000");
        }

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(content);
        }

        return output.ToArray();
    }

    public async Task<byte[]> GetContent(File file)
    {
        var stored = InBucket
            ? await Objects.Get(RequireRelativePath(file))
            : await System.IO.File.ReadAllBytesAsync(ResolvePath(file));
        if (file.StorageProvider != StorageProvider.FileSystemGzip)
        {
            return stored;
        }

        // Validate the stored hash before decoding: GZipStream can accept a missing footer.
        // Size stays logical, while the path and hash always describe the physical bytes.
        if (
            stored.Length < 18
            || stored[0] != 0x1f
            || stored[1] != 0x8b
            || stored[2] != 8
            || file.ContentHash
                != ContentAddressedPath.HashPrefix + ContentAddressedPath.ComputeSha256Hex(stored)
            || file.Size < 0
            || file.Size > Array.MaxLength
            || BinaryPrimitives.ReadUInt32LittleEndian(stored.AsSpan(stored.Length - 4))
                != (uint)file.Size
        )
        {
            throw new InvalidDataException(
                $"Compressed file {file.Id} has invalid storage metadata or bytes."
            );
        }

        using var input = new MemoryStream(stored, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        var content = new byte[(int)file.Size];
        await gzip.ReadExactlyAsync(content);
        if (gzip.ReadByte() != -1)
        {
            throw new InvalidDataException($"Compressed file {file.Id} exceeds its original size.");
        }

        return content;
    }

    public async Task<Stream> OpenRead(File file)
    {
        if (file.StorageProvider == StorageProvider.FileSystemGzip)
        {
            // Preserve seek/length/range semantics for callers; large audio and PDF blobs
            // retain their streaming path and are never selected for text compression.
            return new MemoryStream(await GetContent(file), writable: false);
        }

        return await OpenStoredRead(file, CancellationToken.None);
    }

    internal async Task<bool> HasRetainedContent(File file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Size <= 0 || string.IsNullOrEmpty(file.RelativePath))
            return false;

        try
        {
            if (file.StorageProvider == StorageProvider.FileSystem)
            {
                var length = InBucket
                    ? await Objects.Length(file.RelativePath, token)
                    : new FileInfo(ResolvePath(file)).Length;
                return length == file.Size;
            }

            if (
                file.StorageProvider != StorageProvider.FileSystemGzip
                || string.IsNullOrEmpty(file.ContentHash)
            )
                return false;

            await using var stored = await OpenStoredRead(file, token);
            // Gzip's logical length cannot detect a truncated compressed object on its own.
            // Bound the physical read generously above zlib's worst-case compression overhead.
            if (
                file.Size > Array.MaxLength
                || stored.Length < 18
                || stored.Length > file.Size + file.Size / 16 + 128
            )
                return false;

            var size = new byte[sizeof(uint)];
            stored.Seek(-size.Length, SeekOrigin.End);
            await stored.ReadExactlyAsync(size, token);
            if (BinaryPrimitives.ReadUInt32LittleEndian(size) != file.Size)
                return false;

            stored.Position = 0;
            var hash = await SHA256.HashDataAsync(stored, token);
            return file.ContentHash
                == ContentAddressedPath.HashPrefix + Convert.ToHexStringLower(hash);
        }
        catch (Exception ex)
            when (ex is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException)
        {
            return false;
        }
    }

    private async Task<Stream> OpenStoredRead(File file, CancellationToken token)
    {
        if (InBucket)
        {
            return await Objects.OpenRead(RequireRelativePath(file), token);
        }

        return new FileStream(
            ResolvePath(file),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1 << 16,
            FileOptions.Asynchronous | FileOptions.SequentialScan
        );
    }

    private string ResolvePath(File file) =>
        Path.Join(RequireRoot(), ContentAddressedPath.ToOsPath(RequireRelativePath(file)));

    private static string RequireRelativePath(File file)
    {
        if (string.IsNullOrEmpty(file.RelativePath))
        {
            throw new InvalidOperationException(
                $"File {file.Id} is FileSystem-stored but has no RelativePath."
            );
        }

        return file.RelativePath;
    }

    private string RequireRoot()
    {
        if (string.IsNullOrEmpty(_options.RootPath))
        {
            throw new InvalidOperationException(
                "FileStorage:RootPath is not configured; cannot use the filesystem storage provider."
            );
        }

        return _options.RootPath;
    }
}
