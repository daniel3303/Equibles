namespace Equibles.Integrations.Sec.Models;

/// <summary>When failed archive work is tried again: a delay that doubles from the first to the longest.</summary>
public sealed record SecArchiveRetryPolicy
{
    public TimeSpan FirstDelay { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan LongestDelay { get; init; } = TimeSpan.FromDays(1);

    /// <summary>Attempts after which one filing's failure becomes a lasting gap.</summary>
    public int MaxDocumentAttempts { get; init; } = 5;

    public TimeSpan DelayAfter(int attempts)
    {
        // 2^20 first delays is past any longest delay worth configuring, and cannot overflow.
        var delay = FirstDelay * Math.Pow(2, Math.Clamp(attempts - 1, 0, 20));
        return delay < LongestDelay ? delay : LongestDelay;
    }
}
