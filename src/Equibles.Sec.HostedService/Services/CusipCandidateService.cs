using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Core.AutoWiring;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Keeps the list of numbers no record holds that an issuer's own evidence leads to
/// (<see cref="UnrecordedCusipRule"/>). It reads stored evidence and writes its own table only.
/// </summary>
[Service]
public class CusipCandidateService(
    CusipHandoverEvidenceLoader loader,
    CusipHandoverCandidateRepository candidates,
    CusipCandidateReader reader,
    BackfillStateRepository states,
    TimeProvider timeProvider,
    ILogger<CusipCandidateService> logger
)
{
    /// <summary>
    /// Finds the candidates again and stores what differs, so no change of the archive or of an
    /// identity has to be noticed first.
    /// </summary>
    public async Task Refresh(CancellationToken cancellationToken)
    {
        // A half-read archive makes a stretch look ended.
        var cursor = await states.GetByName(FtdImportService.ListedCusipSettlementCursorName);
        if (cursor?.Floor == null || !FtdImportService.IsArchiveReadThrough(cursor.Floor.Value))
        {
            logger.LogInformation("CUSIP candidates: the fails archive is not read whole, waiting");
            return;
        }

        var directory = await loader.LoadDirectory(cancellationToken);
        var rule = new UnrecordedCusipRule(
            directory.Archive,
            directory.Issuers.ToDictionary(
                entry => entry.Key,
                entry => (entry.Value.MainTicker, entry.Value.MainCusip)
            ),
            directory.OwnCusips,
            directory.CusipHolders
        );
        var found = rule.Find(await reader.LoadStatements(rule.Symbols, cancellationToken));
        var classes = await reader.ReadClasses(
            directory,
            found.Select(number => (number.IssuerId, number.Cusip, number.Symbol)).ToList(),
            cancellationToken
        );

        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var stored = await candidates
            .GetAll()
            .ToDictionaryAsync(row => (row.EquityIssuerId, row.Cusip), cancellationToken);
        var added = 0;
        foreach (var number in found)
        {
            if (!stored.Remove((number.IssuerId, number.Cusip), out var row))
            {
                row = new CusipHandoverCandidate
                {
                    EquityIssuerId = number.IssuerId,
                    Cusip = number.Cusip,
                    FirstSeenOn = today,
                };
                candidates.Add(row);
                added++;
            }
            Describe(row, number, classes[(number.IssuerId, number.Cusip)], today);
        }
        var closed = stored.Values.Where(row => row.ClosedOn == null).ToList();
        foreach (var row in closed)
        {
            row.ClosedOn = today;
            row.ClosedReason = directory.CusipHolders.Contains(row.Cusip)
                ? CusipCandidateClosure.Recorded
                : CusipCandidateClosure.NoLongerOffered;
        }
        await candidates.SaveChanges();
        candidates.ClearChangeTracker();

        var notCommon = classes.Values.Count(reading => reading.IsRead && !reading.IsCommon);
        logger.LogInformation(
            "CUSIP candidates: {Open} open, {NotCommon} of them not common stock, {Added} new, {Closed} closed",
            found.Count,
            notCommon,
            added,
            closed.Count
        );
    }

    private static void Describe(
        CusipHandoverCandidate row,
        UnrecordedCusip number,
        CusipClassReading reading,
        DateOnly today
    )
    {
        row.Symbol = number.Symbol;
        row.IsStated = number.IsStated;
        row.IsContinued = number.IsContinued;
        row.FirstSettledOn = number.FirstSettledOn;
        row.LastSettledOn = number.LastSettledOn;
        row.NextCusip = number.NextCusip;
        row.NextStartsOn = number.NextStartsOn;
        row.NextCusipAtQuarterAfter = number.NextCusipAtQuarterAfter;
        row.QuarterBefore = number.QuarterBefore;
        row.QuarterAfter = number.QuarterAfter;
        if (!row.ComparedCusips.SequenceEqual(number.ComparedCusips))
            row.ComparedCusips = [.. number.ComparedCusips];
        if (!number.Chain.SequenceEqual(ChainedCusip.Read(row.ChainCusips, row.ChainStartsOn)))
        {
            row.ChainCusips = [.. number.Chain.Select(next => next.Cusip)];
            row.ChainStartsOn = [.. number.Chain.Select(next => next.StartsOn)];
        }
        row.OldClass = reading.Describe();
        row.IsNotCommon = reading.IsRead && !reading.IsCommon;
        row.RuleVersion = UnrecordedCusipRule.Version;
        row.LastSeenOn = today;
        row.ClosedOn = null;
        row.ClosedReason = null;
    }
}
