using Equibles.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Web;

public class BoundedReadTests
{
    private static Task<int?> Read(
        Func<CancellationToken, Task<int?>> read,
        CancellationToken requestAborted = default
    ) =>
        BoundedRead.OrDefault(
            "figure",
            read,
            TimeSpan.FromMilliseconds(50),
            NullLogger.Instance,
            requestAborted
        );

    [Fact]
    public async Task OrDefault_AnsweredInTime_ReturnsTheFigure()
    {
        (await Read(_ => Task.FromResult<int?>(7))).Should().Be(7);
    }

    [Fact]
    public async Task OrDefault_ReadFails_ReturnsUnknown()
    {
        (await Read(_ => throw new TimeoutException())).Should().BeNull();
    }

    [Fact]
    public async Task OrDefault_ReadHangs_ReturnsUnknownAtTheLimit()
    {
        (await Read(Hang)).Should().BeNull();
    }

    [Fact]
    public async Task OrDefault_BrowserLeft_StopsInsteadOfReadingOn()
    {
        using var request = new CancellationTokenSource();
        await request.CancelAsync();

        await ((Func<Task>)(() => Read(Hang, request.Token)))
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }

    private static async Task<int?> Hang(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 7;
    }
}
