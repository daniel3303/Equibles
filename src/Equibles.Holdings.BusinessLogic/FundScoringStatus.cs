using Equibles.Core.AutoWiring;
using Equibles.Errors.Repositories;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Whether the stored fund scores can be ranked against each other. A new calculation version
/// fills up filer by filer, and once scoring stands still the scores expire one by one; a ranking
/// of what is there would pass for one of every filer, so its reader asks here first.
/// </summary>
[Service]
public class FundScoringStatus
{
    /// <summary>Scoring goes through its whole list at least once a day.</summary>
    public static readonly TimeSpan MaxRoundAge = TimeSpan.FromDays(3);

    private readonly WorkerCycleRepository _workerCycleRepository;

    public FundScoringStatus(WorkerCycleRepository workerCycleRepository)
    {
        _workerCycleRepository = workerCycleRepository;
    }

    public async Task<bool> IsAlive(
        int windowYears = FundScoringManager.DefaultWindowYears,
        string benchmarkTicker = FundScoringManager.DefaultBenchmark,
        CancellationToken cancellationToken = default
    )
    {
        var completedAt = await _workerCycleRepository.GetCompletedAt(
            FundScoringManager.RoundName(windowYears, benchmarkTicker),
            cancellationToken
        );
        return completedAt >= DateTimeOffset.UtcNow - MaxRoundAge;
    }
}
