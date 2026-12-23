using Equibles.Media.BusinessLogic.Storage.Objects;

namespace Equibles.UnitTests.Media;

/// <summary>
/// The seekable view of a stored object downloads it in windows: a read in sequence grows the
/// window so a long read costs few requests, and a seek starts a small one at the new offset.
/// </summary>
public class ObjectReadStreamTests
{
    private const int Megabyte = 1 << 20;

    private readonly byte[] _object = new byte[(6 * Megabyte) + 5];
    private readonly List<(long From, long Count)> _requests = [];

    public ObjectReadStreamTests()
    {
        new Random(11).NextBytes(_object);
    }

    private ObjectReadStream Open(bool withFirstWindow = true, int cutShortBy = 0) =>
        new(
            _object.Length,
            withFirstWindow ? new MemoryStream(_object, 0, Megabyte) : null,
            Megabyte,
            (from, count, _) =>
            {
                _requests.Add((from, count));
                return Task.FromResult<Stream>(
                    new MemoryStream(_object, (int)from, (int)count - cutShortBy)
                );
            }
        );

    [Fact]
    public async Task AWholeRead_ReturnsEveryByte_InGrowingWindows()
    {
        await using var stream = Open();
        using var read = new MemoryStream();

        await stream.CopyToAsync(read);

        read.ToArray().Should().Equal(_object);
        _requests.Should().Equal((Megabyte, 4L * Megabyte), (5L * Megabyte, Megabyte + 5L));
    }

    [Fact]
    public async Task ARangeRead_AsksOnlyForASmallWindowAtTheOffset()
    {
        await using var stream = Open();
        var buffer = new byte[70_000];

        stream.Seek(3 * Megabyte, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(buffer);

        buffer.Should().Equal(_object.AsSpan(3 * Megabyte, buffer.Length).ToArray());
        _requests.Should().Equal((3L * Megabyte, (long)Megabyte));
    }

    [Fact]
    public async Task ASeekToWhereTheReadAlreadyIs_KeepsTheOpenDownload()
    {
        await using var stream = Open();
        var buffer = new byte[1000];
        await stream.ReadExactlyAsync(buffer);

        stream.Seek(1000, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(buffer);

        buffer.Should().Equal(_object.AsSpan(1000, 1000).ToArray());
        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TheLastBytes_ReadFromTheEnd_AndThenTheStreamIsDone()
    {
        await using var stream = Open(withFirstWindow: false);
        var tail = new byte[5];

        stream.Seek(-5, SeekOrigin.End);
        await stream.ReadExactlyAsync(tail);

        tail.Should().Equal(_object[^5..]);
        (await stream.ReadAsync(new byte[1])).Should().Be(0);
        stream.Position.Should().Be(stream.Length);
    }

    // A download that stops early must not pass for the end of the object.
    [Fact]
    public async Task ADownloadThatEndsEarly_Throws()
    {
        await using var stream = Open(withFirstWindow: false, cutShortBy: 10);
        using var read = new MemoryStream();

        var copy = () => stream.CopyToAsync(read);

        await copy.Should().ThrowAsync<EndOfStreamException>();
    }

    [Fact]
    public void ASeekBeforeTheStart_Throws()
    {
        using var stream = Open();

        var seek = () => stream.Seek(-1, SeekOrigin.Begin);

        seek.Should().Throw<IOException>();
    }
}
