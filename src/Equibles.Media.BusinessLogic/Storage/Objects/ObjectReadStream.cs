namespace Equibles.Media.BusinessLogic.Storage.Objects;

/// <summary>
/// A seekable view of one stored object that downloads it in windows and holds none of it in
/// memory. A read in sequence quadruples the window each time, so a long read costs few requests; a
/// seek starts again from a small one, so the download it abandons is short enough for the
/// connection to be reused instead of dropped (a dropped one costs a new TLS handshake, several
/// times the request itself).
/// </summary>
public sealed class ObjectReadStream : Stream
{
    public const int FirstWindow = 1 << 20;
    private const long LargestWindow = 64L << 20;

    private readonly Func<long, long, CancellationToken, Task<Stream>> _open;
    private Stream _window;
    private long _windowPosition;
    private long _windowLeft;
    private long _windowSize;
    private long _position;

    /// <summary>Opens a view of an object of a known length.</summary>
    /// <param name="length">The object's stored length.</param>
    /// <param name="first">An open download of the object's first <paramref name="firstLength"/> bytes, or null.</param>
    /// <param name="open">Opens a download of a byte count starting at an offset.</param>
    public ObjectReadStream(
        long length,
        Stream first,
        long firstLength,
        Func<long, long, CancellationToken, Task<Stream>> open
    )
    {
        Length = length;
        _window = first;
        _windowLeft = first == null ? 0 : firstLength;
        _windowSize = Math.Max(firstLength, FirstWindow);
        _open = open;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (target < 0)
        {
            throw new IOException("Cannot seek before the start of the object.");
        }

        _position = target;
        return _position;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        if (buffer.IsEmpty || _position >= Length)
        {
            return 0;
        }

        if (_window == null || _windowLeft == 0 || _windowPosition != _position)
        {
            var inSequence = _window != null && _windowPosition == _position;
            if (_window != null)
            {
                await _window.DisposeAsync();
                _window = null;
            }

            _windowSize = inSequence ? Math.Min(_windowSize * 4, LargestWindow) : FirstWindow;
            var count = Math.Min(_windowSize, Length - _position);
            _window = await _open(_position, count, cancellationToken);
            _windowPosition = _position;
            _windowLeft = count;
        }

        var wanted = (int)Math.Min(buffer.Length, _windowLeft);
        var read = await _window.ReadAsync(buffer[..wanted], cancellationToken);
        if (read == 0)
        {
            throw new EndOfStreamException($"The object ended at byte {_position} of {Length}.");
        }

        _position += read;
        _windowPosition += read;
        _windowLeft -= read;
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush() { }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _window?.Dispose();
            _window = null;
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_window != null)
        {
            await _window.DisposeAsync();
            _window = null;
        }

        await base.DisposeAsync();
    }
}
