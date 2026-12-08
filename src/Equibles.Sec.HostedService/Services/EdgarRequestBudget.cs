namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// The EDGAR requests one sweep cycle may spend. Every reader shares the process-wide SEC rate
/// limiter, so a capped cycle drains a backlog in bursts instead of one run that starves the
/// time-sensitive scrapers.
/// </summary>
public sealed class EdgarRequestBudget
{
    public EdgarRequestBudget(int requests)
    {
        Remaining = Math.Max(0, requests);
    }

    public int Remaining { get; private set; }

    public bool Exhausted => Remaining <= 0;

    /// <summary>Reserves <paramref name="requests"/>; false, spending nothing, when fewer remain.</summary>
    public bool TrySpend(int requests)
    {
        if (Remaining < requests)
            return false;

        Remaining -= requests;
        return true;
    }
}
