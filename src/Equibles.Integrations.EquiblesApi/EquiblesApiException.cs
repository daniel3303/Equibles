namespace Equibles.Integrations.EquiblesApi;

// The API refused the call for a reason a retry will not fix soon: a rejected credential, a plan that lacks the data,
// or a used-up daily limit (ResetsAt set).
public class EquiblesApiException : Exception
{
    public int StatusCode { get; }
    public DateTime? ResetsAt { get; }

    public EquiblesApiException(int statusCode, string message, DateTime? resetsAt = null)
        : base(message)
    {
        StatusCode = statusCode;
        ResetsAt = resetsAt;
    }

    public bool IsQuotaExhausted => StatusCode == 429;
    public bool IsCredentialRejected => StatusCode == 401;
}
