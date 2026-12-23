using Equibles.Holdings.HostedService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Holdings;

public class HoldingsSweepVacuumTests
{
    private readonly HoldingsSweepVacuum _vacuum = new();
    private readonly HoldingsTableMaintenanceService _maintenance =
        Substitute.For<HoldingsTableMaintenanceService>(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<HoldingsTableMaintenanceService>>()
        );
    private readonly IServiceProvider _services = Substitute.For<IServiceProvider>();

    public HoldingsSweepVacuumTests() =>
        _services.GetService(typeof(HoldingsTableMaintenanceService)).Returns(_maintenance);

    private Task FinishBatch(DateTime time, bool wrote, bool more)
    {
        if (wrote)
            _vacuum.RecordWrites(time);
        return _vacuum.RunIfDue(more, time, _services, CancellationToken.None);
    }

    [Fact]
    public async Task BoundedBatches_VacuumOnceEvenWhenTheFinalBatchIsEmpty()
    {
        // Consecutive 100-filing batches from the recorded catch-up sweep.
        var start = new DateTime(2026, 12, 7, 3, 2, 33, DateTimeKind.Utc);
        await FinishBatch(start, true, true);
        await FinishBatch(start.AddSeconds(88), true, true);
        await FinishBatch(start.AddSeconds(175), true, true);
        await _maintenance.DidNotReceive().VacuumInstitutionalHoldings(CancellationToken.None);

        await FinishBatch(start.AddMinutes(4), false, false);
        await FinishBatch(start.AddHours(6), false, false);
        await _maintenance.Received(1).VacuumInstitutionalHoldings(CancellationToken.None);
    }

    [Fact]
    public async Task LongReplay_VacuumsHourlyOnlyWhileWritesArePending()
    {
        var start = DateTime.UnixEpoch;
        await FinishBatch(start, true, true);
        await FinishBatch(start.AddMinutes(59), true, true);
        await _maintenance.DidNotReceive().VacuumInstitutionalHoldings(CancellationToken.None);
        await FinishBatch(start.AddHours(1), false, true);
        await FinishBatch(start.AddHours(2), false, true);
        await _maintenance.Received(1).VacuumInstitutionalHoldings(CancellationToken.None);

        await FinishBatch(start.AddHours(2), true, true);
        await FinishBatch(start.AddHours(3), true, true);
        await FinishBatch(start.AddHours(3).AddMinutes(1), false, false);
        await _maintenance.Received(2).VacuumInstitutionalHoldings(CancellationToken.None);
    }

    [Fact]
    public async Task CompletedSweep_RetriesFailedVacuumOnAnEmptyPass()
    {
        var start = DateTime.UnixEpoch;
        _maintenance
            .VacuumInstitutionalHoldings(CancellationToken.None)
            .Returns(Task.FromException(new TimeoutException()), Task.CompletedTask);

        await Assert.ThrowsAsync<TimeoutException>(() => FinishBatch(start, true, false));
        await FinishBatch(start.AddMinutes(2), false, false);
        await _maintenance.Received(2).VacuumInstitutionalHoldings(CancellationToken.None);
    }
}
