using System.Buffers.Binary;
using System.IO;

namespace Equibles.Integrations.Sec;

internal sealed class SecArchiveEncodedInput(Stream source, bool gzip) : Stream
{
    private static readonly uint[] CrcTable = BuildCrcTable();
    private readonly byte[] _tail = new byte[8];
    private readonly byte[] _prefix = new byte[2];
    private readonly byte[] _gzipLookahead = gzip ? new byte[8192 + 8] : null;
    private int _prefixRemaining;
    private int _gzipBuffered;
    private bool _gzipEof;

    internal long BytesRead { get; private set; }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    internal async Task<bool> PrefetchZlibHeader(CancellationToken token)
    {
        await source.ReadExactlyAsync(_prefix, token);
        _prefixRemaining = _prefix.Length;
        var header = BinaryPrimitives.ReadUInt16BigEndian(_prefix);
        return (_prefix[0] & 15) == 8 && _prefix[0] >> 4 <= 7 && header % 31 == 0;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        if (buffer.IsEmpty)
            return 0;

        int count;
        if (_prefixRemaining > 0)
        {
            count = Math.Min(buffer.Length, _prefixRemaining);
            _prefix.AsMemory(_prefix.Length - _prefixRemaining, count).CopyTo(buffer);
            _prefixRemaining -= count;
        }
        else if (gzip)
        {
            count = await ReadGzip(buffer, cancellationToken);
        }
        else
        {
            count = await source.ReadAsync(buffer, cancellationToken);
            if (count == 0)
                throw new InvalidDataException("SEC returned a truncated compressed document");
        }

        RememberTail(buffer.Span[..count]);
        return count;
    }

    private async ValueTask<int> ReadGzip(Memory<byte> buffer, CancellationToken token)
    {
        // Give the decoder the final member's trailer separately so a checksum error
        // cannot hide output from the payload in the same read.
        if (!_gzipEof && _gzipBuffered <= _tail.Length)
        {
            _gzipBuffered += await source.ReadAtLeastAsync(
                _gzipLookahead.AsMemory(_gzipBuffered),
                _tail.Length + 1 - _gzipBuffered,
                throwOnEndOfStream: false,
                token
            );
            _gzipEof = _gzipBuffered <= _tail.Length;
        }

        var available = _gzipEof ? _gzipBuffered : _gzipBuffered - _tail.Length;
        var count = Math.Min(available, buffer.Length);
        _gzipLookahead.AsMemory(0, count).CopyTo(buffer);
        _gzipBuffered -= count;
        _gzipLookahead.AsSpan(count, _gzipBuffered).CopyTo(_gzipLookahead);
        return count;
    }

    private void RememberTail(ReadOnlySpan<byte> bytes)
    {
        // Keep only the gzip trailer, and count transport bytes separately from decoded bytes.
        var start = Math.Max(0, bytes.Length - _tail.Length);
        for (var index = start; index < bytes.Length; index++)
            _tail[(int)((BytesRead + index) % _tail.Length)] = bytes[index];
        BytesRead += bytes.Length;
    }

    internal void ValidateGzip(ReadOnlySpan<byte> decoded)
    {
        // GZipStream validates preceding members but can return EOF for a truncated last member.
        Span<byte> trailer = stackalloc byte[8];
        for (var index = 0; index < trailer.Length; index++)
            trailer[index] = _tail[(int)((BytesRead + index) % _tail.Length)];

        var memberSize = BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]);
        if (
            BytesRead < 18
            || memberSize > decoded.Length
            || BinaryPrimitives.ReadUInt32LittleEndian(trailer)
                != ComputeCrc(decoded[^(int)memberSize..])
        )
            throw new InvalidDataException("SEC gzip body lacks a matching complete trailer");
    }

    private static uint ComputeCrc(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
            crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ value)];
        return ~crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var value = (uint)index;
            for (var bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) == 0 ? 0u : 0xedb88320u);
            table[index] = value;
        }
        return table;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void Flush() => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
