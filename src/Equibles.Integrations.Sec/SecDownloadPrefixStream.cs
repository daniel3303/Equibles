using System.IO;

namespace Equibles.Integrations.Sec;

// A decoder can consume an arbitrarily long header before emitting its first byte.
// The response owns the wire stream and releases it even if a pending read ignores cancellation.
internal sealed class SecDownloadPrefixStream(Stream wire, int limit) : Stream
{
    private int _remaining = limit;

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_remaining == 0)
            return 0;

        var read = await wire.ReadAsync(
            buffer[..Math.Min(buffer.Length, _remaining)],
            cancellationToken
        );
        _remaining -= read;
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
