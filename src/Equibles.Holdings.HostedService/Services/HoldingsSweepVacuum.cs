namespace Equibles.Holdings.HostedService.Services;

internal sealed class HoldingsSweepVacuum
{
    // A replay can replace positions across many bounded passes. Refresh visibility once it
    // drains, or periodically while it continues. Autovacuum covers a process restart.
    private static readonly TimeSpan BacklogInterval = TimeSpan.FromHours(1);
    private DateTime? _pendingSince;

    internal void RecordWrites(DateTime now) => _pendingSince ??= now;

    internal async Task RunIfDue(
        bool sweepContinues,
        DateTime now,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        if (_pendingSince is not { } since || (sweepContinues && now - since < BacklogInterval))
            return;

        var maintenance = services.GetRequiredService<HoldingsTableMaintenanceService>();
        await maintenance.VacuumInstitutionalHoldings(cancellationToken);
        _pendingSince = null;
    }
}
