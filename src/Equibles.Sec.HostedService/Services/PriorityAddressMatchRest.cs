namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// When the stored-text rebuild matches its priority accessions on stored addresses. That match reads the whole
/// document table for each accession, and on a host whose priority filings are stored with their accessions it never
/// finds one. It is asked on the first cycle and for as long as a cycle selects a priority filing; a cycle that asked
/// and selected none rests it. A filing stored without its accession that turns pending during the rest takes its
/// priority turn when the rest ends; until then only the staged queue can reach it, for the forms that queue takes.
/// </summary>
internal sealed class PriorityAddressMatchRest(TimeProvider clock)
{
    internal static readonly TimeSpan Rest = TimeSpan.FromHours(1);

    private DateTimeOffset _due = DateTimeOffset.MinValue;

    public bool Due => clock.GetUtcNow() >= _due;

    /// <summary>
    /// Records what a cycle that matched addresses selected. A cycle that took a filing leaves the match due: the
    /// same accession may name more copies, each found once the one before it is rebuilt.
    /// </summary>
    public void Asked(int prioritiesSelected)
    {
        if (prioritiesSelected == 0)
        {
            _due = clock.GetUtcNow() + Rest;
        }
    }
}
