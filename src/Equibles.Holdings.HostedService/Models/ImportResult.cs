namespace Equibles.Holdings.HostedService.Models;

/// <summary>
/// Outcome of one <see cref="Services.HoldingsImportService.ImportDataSet"/> call.
/// <paramref name="InsertedHoldings"/> is the number of holding rows the import
/// actually upserted — the real-time path treats a non-amendment original that
/// imported as "complete" yet inserted zero holdings as suspect (it does NOT
/// record it processed, so a later cycle retries) rather than silently
/// consuming the filing forever.
/// <paramref name="ConflictedFilings"/> lists the accessions skipped because their positions
/// could not be told apart under their retained observation identities. The import still
/// completes — the conflict is a stored-data defect that no retry can clear — so the caller has
/// to surface these, or the skip is invisible.
/// <paramref name="HoldingsUntouched"/> is true only for the returns that precede every holdings
/// write; recovery relies on it to skip re-applying a tail that nothing changed.
/// <paramref name="UntrackedPositionsOnly"/> narrows <paramref name="NoTrackedStocks"/>: the source
/// carried positions, none resolved, and the identity directory already holds tracked CUSIPs, so
/// this is a filing with nothing to track rather than a cold start waiting for CUSIPs to seed.
/// </summary>
public record ImportResult(
    int SubmissionCount,
    bool IsComplete,
    int InsertedHoldings = 0,
    IReadOnlyList<string> ConflictedFilings = null,
    bool NoTrackedStocks = false,
    bool HoldingsUntouched = false,
    bool UntrackedPositionsOnly = false,
    IReadOnlyList<DateOnly> VacatedDates = null
)
{
    public bool IntentionalExclusion { get; init; }
    public IReadOnlyList<string> ConflictedFilings { get; init; } = ConflictedFilings ?? [];
    public IReadOnlyList<DateOnly> VacatedDates { get; init; } = VacatedDates ?? [];
}
