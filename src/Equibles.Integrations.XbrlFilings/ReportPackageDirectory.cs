using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Equibles.Integrations.XbrlFilings;

// The parts of the ZIP format a ranged read of a report package needs: the end record, the central directory and
// one entry's local header. A package past the classic format's limits (ZIP64) is refused, never guessed at.
internal static class ReportPackageDirectory
{
    private const uint EndSignature = 0x06054b50;
    private const uint DirectorySignature = 0x02014b50;
    private const uint LocalSignature = 0x04034b50;
    private const int EndLength = 22;
    internal const int LocalHeaderLength = 30;

    // The end record sits within the last 22 bytes plus the longest comment the format allows.
    internal const int TailLength = EndLength + ushort.MaxValue;

    internal static (long Offset, int Length) Directory(byte[] tail)
    {
        for (var at = tail.Length - EndLength; at >= 0; at--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at)) != EndSignature)
                continue;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 12));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 16));
            if (length == uint.MaxValue || offset == uint.MaxValue)
                throw new InvalidDataException("ZIP64 report packages are not read by range.");
            if (length > int.MaxValue)
                throw new InvalidDataException(
                    "The report package directory states an impossible size."
                );
            return (offset, (int)length);
        }
        throw new InvalidDataException("The report package has no ZIP end record.");
    }

    internal static List<ReportPackageEntry> Entries(byte[] directory)
    {
        var entries = new List<ReportPackageEntry>();
        var at = 0;
        while (at + 46 <= directory.Length)
        {
            var span = directory.AsSpan(at);
            if (BinaryPrimitives.ReadUInt32LittleEndian(span) != DirectorySignature)
                throw new InvalidDataException("The report package directory is malformed.");
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(span[8..]);
            var method = BinaryPrimitives.ReadUInt16LittleEndian(span[10..]);
            var compressed = BinaryPrimitives.ReadUInt32LittleEndian(span[20..]);
            var uncompressed = BinaryPrimitives.ReadUInt32LittleEndian(span[24..]);
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[28..]);
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(span[30..]);
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(span[32..]);
            var local = BinaryPrimitives.ReadUInt32LittleEndian(span[42..]);
            if (at + 46 + nameLength > directory.Length)
                throw new InvalidDataException("The report package directory is truncated.");
            if (
                compressed == uint.MaxValue
                || uncompressed == uint.MaxValue
                || local == uint.MaxValue
            )
                throw new InvalidDataException("ZIP64 report packages are not read by range.");
            // Bit 11 marks a UTF-8 name; the format's default is code page 437, which ASCII paths share.
            var name =
                (flags & 0x0800) != 0
                    ? Encoding.UTF8.GetString(span.Slice(46, nameLength))
                    : Encoding.ASCII.GetString(span.Slice(46, nameLength));
            entries.Add(new ReportPackageEntry(name, method, compressed, uncompressed, local));
            at += 46 + nameLength + extraLength + commentLength;
        }
        return entries;
    }

    // Where the entry's data starts within a read that began at its local header, or -1 when the read is too
    // short to say.
    internal static int DataStart(byte[] read)
    {
        if (read.Length < LocalHeaderLength)
            return -1;
        if (BinaryPrimitives.ReadUInt32LittleEndian(read) != LocalSignature)
            throw new InvalidDataException("The report package entry has no local header.");
        return LocalHeaderLength
            + BinaryPrimitives.ReadUInt16LittleEndian(read.AsSpan(26))
            + BinaryPrimitives.ReadUInt16LittleEndian(read.AsSpan(28));
    }

    internal static byte[] Inflate(ReportPackageEntry entry, ReadOnlySpan<byte> data)
    {
        byte[] bytes;
        if (entry.Method == 0)
        {
            bytes = data.ToArray();
        }
        else if (entry.Method == 8)
        {
            using var input = new MemoryStream(data.ToArray());
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[16_384];
            int read;
            while ((read = deflate.Read(buffer)) > 0)
            {
                if (output.Length + read > entry.Uncompressed)
                    throw new InvalidDataException(
                        "A report package entry inflates past its stated size."
                    );
                output.Write(buffer, 0, read);
            }
            bytes = output.ToArray();
        }
        else
        {
            throw new InvalidDataException(
                $"Report package entries compressed with method {entry.Method} are not read."
            );
        }
        if (bytes.LongLength != entry.Uncompressed)
            throw new InvalidDataException(
                "A report package entry is shorter than its stated size."
            );
        return bytes;
    }
}

internal sealed record ReportPackageEntry(
    string Name,
    ushort Method,
    uint Compressed,
    uint Uncompressed,
    uint LocalOffset
);
