using Equibles.Media.BusinessLogic;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.UnitTests.Media;

public class GzipCompressorReadBoundedTests
{
    private const int Limit = 64;

    [Theory]
    [InlineData(Limit - 1)]
    [InlineData(Limit)]
    public async Task ReadBounded_PayloadFits_ReturnsEveryByte(int size)
    {
        var (files, file) = Stored();
        var bytes = Enumerable.Range(0, size).Select(value => (byte)value).ToArray();
        using var source = new MemoryStream(GzipCompressor.Compress(bytes));
        files.OpenRead(file).Returns(source);

        var read = await GzipCompressor.ReadBounded(files, file, Limit, CancellationToken.None);

        read.Should().Equal(bytes);
        source.CanRead.Should().BeFalse();
    }

    [Fact]
    public async Task ReadBounded_PayloadExceedsLimit_LeavesTheRestOfTheStreamUnread()
    {
        var (files, file) = Stored();
        var source = Substitute.For<Stream>();
        source.CanRead.Returns(true);
        var firstMember = GzipCompressor.Compress(new byte[Limit + 1]);
        var reads = 0;
        source
            .ReadAsync(Arg.Any<Memory<byte>>(), CancellationToken.None)
            .Returns(call =>
            {
                if (reads++ > 0)
                    throw new IOException("The next gzip member could not be read.");
                firstMember.AsMemory().CopyTo(call.Arg<Memory<byte>>());
                return ValueTask.FromResult(firstMember.Length);
            });
        files.OpenRead(file).Returns(source);

        var read = await GzipCompressor.ReadBounded(files, file, Limit, CancellationToken.None);

        read.Should().BeNull();
        reads.Should().Be(1);
        await source.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task ReadBounded_NoBackingBytes_ReportsTheMissingInput()
    {
        var (files, file) = Stored();
        files.OpenRead(file).Returns((Stream)null);

        var read = () => GzipCompressor.ReadBounded(files, file, Limit, CancellationToken.None);

        await read.Should().ThrowAsync<ArgumentNullException>().WithParameterName("buffer");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadBounded_RequiredStoredBytesAreMissing_ReportsEmptyInput(bool hasStream)
    {
        var (files, file) = Stored();
        using var source = hasStream ? new MemoryStream() : null;
        files.OpenRead(file).Returns(source);

        var read = () =>
            GzipCompressor.ReadBounded(
                files,
                file,
                Limit,
                CancellationToken.None,
                requireStoredBytes: true
            );

        await read.Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("The stored report is empty.");
    }

    [Fact]
    public async Task ReadBounded_CorruptGzip_PropagatesInvalidData()
    {
        var (files, file) = Stored();
        using var source = new MemoryStream("plain data"u8.ToArray());
        files.OpenRead(file).Returns(source);

        var read = () => GzipCompressor.ReadBounded(files, file, Limit, CancellationToken.None);

        await read.Should().ThrowAsync<InvalidDataException>();
        source.CanRead.Should().BeFalse();
    }

    [Fact]
    public async Task ReadBounded_CancelledWhileReading_PropagatesCancellationAndClosesStream()
    {
        var (files, file) = Stored();
        using var cancellation = new CancellationTokenSource();
        var source = Substitute.For<Stream>();
        source.CanRead.Returns(true);
        source
            .ReadAsync(Arg.Any<Memory<byte>>(), cancellation.Token)
            .Returns(_ =>
            {
                cancellation.Cancel();
                return ValueTask.FromCanceled<int>(cancellation.Token);
            });
        files.OpenRead(file).Returns(source);

        var read = () => GzipCompressor.ReadBounded(files, file, Limit, cancellation.Token);

        var exception = await read.Should().ThrowAsync<OperationCanceledException>();
        exception.Which.CancellationToken.Should().Be(cancellation.Token);
        await source.Received(1).DisposeAsync();
    }

    private static (IFileManager Files, File File) Stored() =>
        (Substitute.For<IFileManager>(), new File());
}
