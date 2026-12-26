using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>Serial replay of one completed daily selection. Waiting never owns a service scope.</summary>
internal sealed class ReportReplayDrain(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    Func<bool> enabled,
    ILogger logger
)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Budget = TimeSpan.FromHours(4);
    private const int FailureLimit = 5;

    internal int Starts { get; private set; }
    internal int Attempted { get; private set; }
    internal int Changed { get; private set; }
    internal int Unchanged { get; private set; }
    internal int Parked { get; private set; }
    internal int Stale { get; private set; }
    internal int Failed { get; private set; }
    internal int Skipped { get; private set; }
    internal string StopReason { get; private set; } = "NotStarted";

    internal int Deferred(ReportReplayBatch batch) =>
        batch.Eligible - Changed - Unchanged - Parked - Skipped;

    internal async Task Run(ReportReplayBatch batch, CancellationToken stoppingToken)
    {
        var start = clock.GetTimestamp();
        using var limit = new CancellationTokenSource(Budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            limit.Token
        );
        var token = linked.Token;
        var paused = new HashSet<ReportKey>();
        var failures = 0;
        long? previous = null;

        bool CanStart()
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested || clock.GetElapsedTime(start) >= Budget)
                StopReason = "Deadline";
            else if (!enabled())
                StopReason = "Disabled";
            else
                return true;
            return false;
        }

        // Recheck after the group and row locks too. A slow lock acquisition must
        // neither authorize work past the deadline nor let two reservations bunch up.
        bool BeforeReservation()
        {
            if (!CanStart())
                return false;
            previous = clock.GetTimestamp();
            return true;
        }

        try
        {
            foreach (var candidate in batch.Candidates)
            {
                if (!CanStart())
                    return;
                if (paused.Contains(candidate.Key))
                    continue;

                for (var retry = 0; retry <= 1; retry++)
                {
                    if (!CanStart())
                        return;
                    while (previous is { } last && clock.GetElapsedTime(last) < Interval)
                    {
                        var wait = Interval - clock.GetElapsedTime(last);
                        var remaining = Budget - clock.GetElapsedTime(start);
                        if (remaining <= wait)
                        {
                            StopReason = "Deadline";
                            return;
                        }
                        if (wait > TimeSpan.Zero)
                            await Task.Delay(
                                TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)),
                                clock,
                                token
                            );
                        if (!CanStart())
                            return;
                    }
                    previous = clock.GetTimestamp();
                    Starts++;
                    try
                    {
                        var outcome = await Attempt(candidate, BeforeReservation, token);
                        switch (outcome)
                        {
                            case RepeatedReportReplay.Outcome.Stopped:
                                return;
                            case RepeatedReportReplay.Outcome.Ineligible:
                                Skipped++;
                                break;
                            case RepeatedReportReplay.Outcome.Changed:
                                Changed++;
                                failures = 0;
                                break;
                            case RepeatedReportReplay.Outcome.Unchanged:
                                Unchanged++;
                                failures = 0;
                                break;
                            case RepeatedReportReplay.Outcome.Parked:
                                Parked++;
                                break;
                        }
                    }
                    catch (DbUpdateConcurrencyException) when (!token.IsCancellationRequested)
                    {
                        Stale++;
                        // Retry just this ID from a fresh group read, at the same rate.
                        continue;
                    }
                    catch (Exception exception) when (!token.IsCancellationRequested)
                    {
                        Failed++;
                        paused.Add(candidate.Key);
                        logger.LogWarning(
                            exception,
                            "Replaying European report {DocumentId} failed.",
                            candidate.DocumentId
                        );
                        if (++failures == FailureLimit)
                        {
                            StopReason = "FailureLimit";
                            logger.LogError(
                                "Stopping European report replay after {FailureCount} consecutive failures.",
                                failures
                            );
                            return;
                        }
                    }
                    break;
                }
            }
            StopReason = batch.Truncated == 0 ? "Finished" : "Truncated";
        }
        catch (OperationCanceledException)
            when (limit.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            StopReason = "Deadline";
        }
    }

    private async Task<RepeatedReportReplay.Outcome> Attempt(
        ReportReplayBatch.Candidate candidate,
        Func<bool> beforeReservation,
        CancellationToken token
    )
    {
        await using var scope = scopes.CreateAsyncScope();
        var replay = scope.ServiceProvider.GetRequiredService<RepeatedReportReplay>();
        try
        {
            return await replay.Run(candidate.Key, candidate.DocumentId, beforeReservation, token);
        }
        catch (Exception ex)
            when (replay.LastAttemptReserved
                && ex is not DbUpdateConcurrencyException and not OperationCanceledException
            )
        {
            Parked++;
            throw;
        }
        finally
        {
            if (replay.Reserved)
                Attempted++;
        }
    }
}
