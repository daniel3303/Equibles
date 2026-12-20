using System.Text.Json;

namespace Equibles.CommonStocks.BusinessLogic.IdentityEvidence;

/// <summary>
/// Why a read is no evidence, in a bounded code and an exception type. Nothing here carries the
/// exception's text, which can quote an address, a header or the answer itself.
/// </summary>
public sealed record IdentityCaptureFailure(string Code, string ExceptionType = null)
{
    public const string Network = "network";
    public const string Timeout = "timeout";
    public const string Cancelled = "cancelled";
    public const string InvalidContent = "invalid-content";
    public const string LayoutChanged = "layout-changed";

    /// <summary>A stated row holds text no column can hold, so none of the answer is evidence.</summary>
    public const string NotStorable = "not-storable";
    public const string Unexpected = "unexpected";

    public static IdentityCaptureFailure Of(Exception exception) =>
        new(CodeOf(exception), exception.GetType().Name);

    private static string CodeOf(Exception exception) =>
        exception switch
        {
            HttpRequestException { StatusCode: { } status } => $"http-{(int)status}",
            // How SecEdgarClient raises a request that ran out of time.
            HttpRequestException
            {
                InnerException: OperationCanceledException or TimeoutException
            } => Timeout,
            HttpRequestException => Network,
            TimeoutException => Timeout,
            OperationCanceledException { InnerException: TimeoutException } => Timeout,
            OperationCanceledException => Cancelled,
            JsonException or FormatException or InvalidDataException => InvalidContent,
            IOException => Network,
            _ => Unexpected,
        };
}
