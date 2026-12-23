using System.Net;
using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.IdentityEvidence;

namespace Equibles.UnitTests.CommonStocks;

public class IdentityCaptureFailureTests
{
    private const string Secret = "https://user:pass@example.com/?key=abc123";

    public static TheoryData<Exception, string> Failures =>
        new()
        {
            { new HttpRequestException(Secret, null, HttpStatusCode.Forbidden), "http-403" },
            { new HttpRequestException(Secret), "network" },
            { new HttpRequestException(Secret, new TaskCanceledException()), "timeout" },
            { new IOException(Secret), "network" },
            { new TimeoutException(Secret), "timeout" },
            { new TaskCanceledException(Secret, new TimeoutException()), "timeout" },
            { new OperationCanceledException(Secret), "cancelled" },
            { new JsonException(Secret), "invalid-content" },
            { new FormatException(Secret), "invalid-content" },
            { new InvalidDataException(Secret), "invalid-content" },
            { new InvalidOperationException(Secret), "unexpected" },
        };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Of_KeepsACodeAndTheTypeAndNeverTheText(Exception exception, string code)
    {
        var failure = IdentityCaptureFailure.Of(exception);

        failure.Should().Be(new IdentityCaptureFailure(code, exception.GetType().Name));
        failure.ToString().Should().NotContain("abc123");
    }
}
