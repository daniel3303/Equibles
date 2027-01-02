using System.IO.Compression;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.Media.BusinessLogic;

/// <summary>
/// Gzip helper for the internal blobs the application caches (the XBRL envelope
/// on a document, the ownership XML on an insider filing). Shared so capture and
/// replay use the same compression.
/// </summary>
public static class GzipCompressor
{
    public static byte[] Compress(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
        {
            gzip.Write(raw, 0, raw.Length);
        }
        return output.ToArray();
    }

    public static byte[] Decompress(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>
    /// Reads a stored gzip blob up to its uncompressed limit. Returns null when the
    /// blob exceeds the limit, and propagates storage, decompression and cancellation errors.
    /// </summary>
    public static async Task<byte[]> ReadBounded(
        IFileManager files,
        File file,
        long maximumBytes,
        CancellationToken token,
        bool requireStoredBytes = false
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        token.ThrowIfCancellationRequested();
        await using var input = await files.OpenRead(file);
        token.ThrowIfCancellationRequested();
        if (requireStoredBytes && (input == null || input is { CanSeek: true, Length: 0 }))
            throw new InvalidDataException("The stored report is empty.");
        // Keep the missing-buffer failure of Decompress for existing readers.
        if (input == null)
            throw new ArgumentNullException("buffer");

        using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var remaining = maximumBytes - output.Length;
            var count = (int)Math.Min(buffer.Length - 1, remaining) + 1;
            var read = await gzip.ReadAsync(buffer.AsMemory(0, count), token);
            token.ThrowIfCancellationRequested();
            if (read == 0)
                return output.ToArray();
            if (read > remaining)
                return null;
            output.Write(buffer, 0, read);
        }
    }
}
