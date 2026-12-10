namespace Equibles.CommonStocks.Repositories.Models;

/// <summary>
/// What a bare ticker no current US issuer answers held before: AnyRetired says some retired US listing carried it
/// (even when two former issuers make it ambiguous), so a reader never hands that ticker to a listing abroad; Note
/// tells the caller where that issuer went, null when nothing retired carried it.
/// </summary>
public sealed record RetiredUsTickerInfo(bool AnyRetired, string Note)
{
    public static readonly RetiredUsTickerInfo None = new(false, null);
}
