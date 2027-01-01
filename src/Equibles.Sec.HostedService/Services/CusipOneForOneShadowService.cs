using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Stores what <see cref="OneForOneContinuityRule"/> says about every number the verdicts refuse as an
/// earlier registrant's, on the evidence they were judged with. Nothing decides on what it writes.
/// </summary>
[Service]
public class CusipOneForOneShadowService(
    CusipOneForOneShadowRepository shadows,
    CusipReorgExchangeEvidenceRepository exchanges,
    LateCusipSeriesRepository series,
    LateCusipQuarterRepository quarters,
    IOptions<WorkerOptions> workerOptions,
    TimeProvider timeProvider,
    ILogger<CusipOneForOneShadowService> logger
)
{
    private readonly int _readerFloor = workerOptions.Value.ReorgExchangeReaderFloor;

    /// <param name="readLists">
    /// Reads filing lists into the evidence; false when some were left for a later pass.
    /// </param>
    /// <returns>Whether every filing list the tests ask for was asked for.</returns>
    public async Task<bool> Refresh(
        UnrecordedVerdictEvidence evidence,
        IReadOnlyCollection<UnrecordedVerdictCase> cases,
        IReadOnlyCollection<UnrecordedVerdict> verdicts,
        IReadOnlyCollection<CusipHandoverCandidate> candidates,
        Func<IReadOnlyCollection<string>, Task<bool>> readLists,
        CancellationToken cancellationToken
    )
    {
        var refused = verdicts
            .Where(OtherRegistrant.IsRefusedAsOther)
            .ToDictionary(verdict => (verdict.IssuerId, verdict.Cusip));
        var judged = cases.Where(row => refused.ContainsKey((row.IssuerId, row.Cusip))).ToList();
        var ofIssuer = verdicts.ToLookup(verdict => verdict.IssuerId);
        var late = await LoadSequences(refused, cancellationToken);
        var filings = await LoadExchanges(refused.Keys.ToList(), cancellationToken);
        List<OneForOneContinuity> Judge() =>
            judged
                .Select(row =>
                {
                    var key = (row.IssuerId, row.Cusip);
                    return OneForOneContinuityRule.Judge(
                        evidence,
                        row,
                        refused[key],
                        ofIssuer[row.IssuerId],
                        late[key],
                        filings[key].ToList()
                    );
                })
                .ToList();

        var results = Judge();
        var needed = results
            .SelectMany(result => result.FilingListsNeeded)
            .ToHashSet(StringComparer.Ordinal);
        var isComplete = true;
        if (needed.Count > 0)
        {
            isComplete = await readLists(needed);
            results = Judge();
        }
        var (changed, removed) = await Store(results, candidates, cancellationToken);

        logger.LogInformation(
            "CUSIP one-for-one shadow: {Judged} numbers of another registrant, {Admitted} would be admitted, {Wanted} wait for a filing, {Changed} changed, {Removed} no longer refused",
            results.Count,
            results.Count(result => result.Outcome == OneForOneOutcome.Admit),
            await shadows.GetEvidenceWanted(_readerFloor).CountAsync(cancellationToken),
            changed,
            removed
        );
        return isComplete;
    }

    private async Task<Dictionary<(Guid IssuerId, string Cusip), LateCusipSequence>> LoadSequences(
        IReadOnlyDictionary<(Guid IssuerId, string Cusip), UnrecordedVerdict> refused,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = refused.Keys.Select(key => key.IssuerId).Distinct().ToList();
        var watched = (
            await series
                .GetAll()
                .AsNoTracking()
                .Where(row => issuerIds.Contains(row.EquityIssuerId))
                .ToListAsync(cancellationToken)
        ).ToDictionary(row => (row.EquityIssuerId, row.Cusip));
        var ids = watched
            .Where(entry => refused.ContainsKey(entry.Key))
            .Select(entry => entry.Value.Id)
            .ToList();
        var stored = (
            await quarters
                .GetAll()
                .Where(row => ids.Contains(row.SeriesId))
                .Select(row => new
                {
                    row.SeriesId,
                    row.NearestIsHeld,
                    row.RuleVersion,
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.SeriesId, row => (row.NearestIsHeld, row.RuleVersion));
        return refused.ToDictionary(
            entry => entry.Key,
            entry =>
            {
                var row = watched.GetValueOrDefault(entry.Key);
                return LateCusipSequence.Read(
                    row,
                    entry.Value.LastSettledOn,
                    row == null ? [] : stored[row.Id].ToList()
                );
            }
        );
    }

    private async Task<ILookup<(Guid IssuerId, string Cusip), ReorgExchangeFiling>> LoadExchanges(
        IReadOnlyCollection<(Guid IssuerId, string Cusip)> refused,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = refused.Select(key => key.IssuerId).Distinct().ToList();
        var rows = await exchanges
            .GetAll()
            .Where(row =>
                issuerIds.Contains(row.EquityIssuerId) && row.ReaderVersion >= _readerFloor
            )
            .Select(row => new
            {
                row.EquityIssuerId,
                row.Cusip,
                row.PredecessorCik,
                row.OldClassKey,
                row.LastSettledOn,
                row.Status,
            })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(
            row => (row.EquityIssuerId, row.Cusip),
            row => new ReorgExchangeFiling(
                row.PredecessorCik,
                row.OldClassKey,
                row.LastSettledOn,
                row.Status
            )
        );
    }

    // One save, so a pass that stops leaves the rows of the pass before it whole.
    private async Task<(int Changed, int Removed)> Store(
        IReadOnlyCollection<OneForOneContinuity> results,
        IReadOnlyCollection<CusipHandoverCandidate> candidates,
        CancellationToken cancellationToken
    )
    {
        var byNumber = candidates.ToDictionary(row => (row.EquityIssuerId, row.Cusip));
        var stored = await shadows
            .GetAll()
            .ToDictionaryAsync(row => row.CandidateId, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var changed = 0;
        foreach (var result in results)
        {
            var candidate = byNumber[(result.Baseline.IssuerId, result.Baseline.Cusip)];
            var isNew = !stored.Remove(candidate.Id, out var row);
            if (isNew)
                shadows.Add(row = new CusipOneForOneShadow { CandidateId = candidate.Id });
            Describe(row, candidate, result);
            if (!isNew && !shadows.HasChanges(row))
                continue;
            row.JudgedAt = now;
            changed++;
        }
        // The rest are refused for another reason now, or not at all.
        shadows.Delete(stored.Values);
        if (changed + stored.Count > 0)
            await shadows.SaveChanges();
        shadows.ClearChangeTracker();
        return (changed, stored.Count);
    }

    private static void Describe(
        CusipOneForOneShadow row,
        CusipHandoverCandidate candidate,
        OneForOneContinuity result
    )
    {
        var baseline = result.Baseline;
        row.BaselineVerdict = baseline.Outcome;
        row.BaselineReason = baseline.Reason;
        row.BaselineRuleVersion = UnrecordedVerdictRule.Version;
        row.LastSettledOn = baseline.LastSettledOn;
        row.OldClassKey = result.OldClassKey;
        row.Predecessor = result.Predecessor;
        row.PredecessorCik = result.Named.Company;
        row.PredecessorWitnesses = result.Named.Witnesses;
        row.OtherWitnesses = result.Named.Others;
        row.IsStatedByAnother = result.IsStatedByAnother;
        row.MarketExit = result.MarketExit;
        row.ExitOn = result.ExitOn;
        row.LastSeenOn = result.LastSeenOn;
        row.OwnNumbers = result.OwnNumbers;
        row.OwnCusipEnded = result.OwnCusipEnded;
        row.OwnCusipEndedOn = result.OwnCusipEndedOn;
        row.Solvency = result.Solvency;
        row.BankruptcyOn = result.BankruptcyOn;
        row.Holders = result.Holders;
        row.ComparedCusip = candidate.NextCusipAtQuarterAfter;
        row.CommonFilers = result.HoldersRead?.Figures?.Common;
        row.SameCount = result.HoldersRead?.Figures?.SameCount;
        row.AreHeldTogether = result.HoldersRead?.AreHeldTogether == true;
        row.IsUsedLate = result.HoldersRead?.IsUsedLate == true;
        row.LatePositions = result.LatePositions;
        row.LateSequence = result.Late.State;
        row.LateQuarters = result.Late.Quarters;
        row.HeldQuarters = result.Late.Held;
        row.LateStopsBefore = result.Late.StopsBefore;
        row.Exchange = result.Exchange;
        row.VerifiedFilings = result.VerifiedFilings;
        row.ContraryFilings = result.ContraryFilings;
        row.UnreadableFilings = result.UnreadableFilings;
        row.Outcome = result.Outcome;
        row.RuleVersion = OneForOneContinuityRule.Version;
    }
}
