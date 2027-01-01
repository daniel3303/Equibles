using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>Backfills original filing legs and revisits decisions as the evidence changes.</summary>
[Service]
public class LatePositionService(
    EquiblesFinancialDbContext db,
    HoldingsImportService importer,
    HoldingsDataSetClient archives,
    Realtime13FIngestionService realtime,
    HoldingsRealtimeReplaySignal signal,
    ILogger<LatePositionService> logger,
    LateSourceProgress progress = null
)
{
    internal const int BatchSize = 100;
    private const int RealtimeBatch = 10;
    private readonly LateSourceProgress _progress = progress ?? new();

    public async Task<bool> Refresh(DateTime oldest, CancellationToken token)
    {
        var watches = await LateWatch.Load(db, null, token);
        if (watches.Count == 0)
            return false;
        var min = DateOnly.FromDateTime(oldest);
        var more = await Backfill(watches, oldest, min, token);
        if (importer.EnforcesLatePositions)
            more |= await ReadRealtime(watches, min, token);
        more |= await Reconcile(token);
        logger.LogInformation(
            "Late 13F evidence: {Aliases} aliases, {Undated} undated, {Unproven} without proof, "
                + "{Incomplete} incomplete or disputed, {Enforced} enforcement",
            watches.Count,
            watches.Values.Count(w => w.Last == null),
            watches.Values.Count(w => !w.Documented),
            watches.Values.Count(w => w.Documented && !w.Complete),
            importer.EnforcesLatePositions
        );
        return more;
    }

    // The absence of the leg is the durable worklist. Read the actual archive, since its filing
    // summary can contain a partial sum and says nothing about discretion or voting authority.
    private async Task<bool> Backfill(
        Dictionary<string, LateWatch> watches,
        DateTime oldest,
        DateOnly min,
        CancellationToken token
    )
    {
        var old = watches.Keys.ToArray();
        var candidates = db.Set<CusipArchiveFiling>().AsNoTracking();
        if (_progress.ArchiveThrough is { } through)
            candidates = candidates.Where(f => f.FilingDate > through);
        var due = await (
            from filing in candidates
            join alias in db.Set<CommonStocks.Data.Models.EquityIssuerCusipAlias>()
                on filing.Cusip equals alias.Cusip
            join active in db.Set<CommonStocks.Data.Models.LateCusipSeries>()
                .Where(s => s.IsActive && s.IsConverted)
                on new { alias.EquityIssuerId, alias.Cusip } equals new
                {
                    active.EquityIssuerId,
                    active.Cusip,
                }
                into series
            from active in series.DefaultIfEmpty()
            let last = alias.LastSettledOn ?? active.LastSettledOn
            where
                old.Contains(filing.Cusip)
                && filing.ReportDate >= min
                && filing.Shares != null
                && (last == null || filing.ReportDate > last)
                && !db.Set<LateCusipPosition>()
                    .Any(p =>
                        p.AccessionNumber == filing.AccessionNumber
                        && p.Cusip == filing.Cusip
                        && p.EquityIssuerId == alias.EquityIssuerId
                    )
            orderby filing.FilingDate, filing.AccessionNumber
            select new
            {
                filing.AccessionNumber,
                filing.FilingDate,
                filing.Cusip,
                filing.ReportDate,
            }
        )
            .Take(BatchSize)
            .ToListAsync(token);
        if (due.Count == 0)
        {
            _progress.ArchiveThrough = null;
            return false;
        }
        var periods = HoldingsDataSetClient
            .GetDataSetFileNames(oldest.Year > 2013 ? oldest.AddYears(-1) : oldest)
            .Select(name => (Name: name, End: Holdings13FRealtimeWorker.ParseDataSetEndDate(name)))
            .OrderBy(x => x.End)
            .ToList();
        var next = periods.FirstOrDefault(x => x.End >= due[0].FilingDate);
        if (next.Name == null)
        {
            _progress.ArchiveThrough = null;
            return false;
        }
        var requested = due.Where(f => f.FilingDate <= next.End)
            .Select(f => f.AccessionNumber)
            .ToHashSet();
        int count;
        try
        {
            using var archive = await archives.DownloadDataSet(next.Name, token);
            count = await importer.RecordLate(archive, requested, min, token);
            if (count == 0)
                logger.LogWarning(
                    "Late 13F archive returned no matching evidence; retrying next sweep"
                );
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            // A source outage must not delay withdrawals based on evidence already stored.
            logger.LogWarning(
                "Late 13F archive deferred until the next sweep ({Failure})",
                error.GetType().Name
            );
            count = 0;
        }
        if (count == 0)
            _progress.ArchiveThrough = next.End;
        logger.LogInformation(
            "Late 13F backfill: {Recorded} source legs, {BeforeSettlement} filed before settlement",
            count,
            due.Count(f => f.FilingDate < watches[f.Cusip].Last)
        );
        return due.Count == BatchSize || due.Any(f => f.FilingDate > next.End);
    }

    // A surviving live CUSIP can hide the old component of a merged realtime position.
    // Read the complete submission through the normal source reader, without ingesting it.
    private async Task<bool> ReadRealtime(
        Dictionary<string, LateWatch> watches,
        DateOnly min,
        CancellationToken token
    )
    {
        var ids = watches.Values.Select(w => w.IssuerId).Distinct().ToList();
        var numbers = watches.Values.SelectMany(w => w.Numbers()).Distinct().ToArray();
        // One alias's read can lag another's. A global maximum could hide a contribution
        // in a realtime filing while its own old number has not been read yet.
        var old = watches.Keys.ToArray();
        var through = await db.Set<CusipArchiveRead>()
            .Where(r => r.ReportDate == null && old.Contains(r.Cusip))
            .Select(r => r.ReadThrough)
            .ToListAsync(token);
        var since = through.Count == old.Length ? through.Min() : min;
        var candidates = db.Set<InstitutionalHolding>().AsNoTracking();
        if (_progress.RealtimeAfter is { } after)
            candidates = candidates.Where(h =>
                h.FilingDate > after.Filed
                || (
                    h.FilingDate == after.Filed
                    && string.Compare(h.AccessionNumber, after.Accession) > 0
                )
            );
        var rows = await candidates
            .Where(h =>
                h.FilingType == FilingType.Form13F
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
                && h.FilingDate > since
                && h.ReportDate >= min
                && ids.Contains(h.EquityIssuerId)
                && numbers.Contains(h.Cusip.ToUpper())
                && db.Set<ProcessedFiling>().Any(f => f.AccessionNumber == h.AccessionNumber)
                && !db.Set<LateCusipPosition>()
                    .Any(p =>
                        p.AccessionNumber == h.AccessionNumber
                        && p.EquityIssuerId == h.EquityIssuerId
                    )
            )
            .Select(h => new
            {
                h.AccessionNumber,
                h.InstitutionalHolder.Cik,
                h.FilingDate,
                h.ReportDate,
            })
            .Distinct()
            .OrderBy(f => f.FilingDate)
            .ThenBy(f => f.AccessionNumber)
            .Take(RealtimeBatch)
            .ToListAsync(token);
        var deferred = false;
        foreach (var book in rows.GroupBy(row => (row.Cik, row.ReportDate)))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var filings = await realtime.ReadLateBook(
                    book.Key.Cik,
                    book.Key.ReportDate,
                    book.Max(row => row.FilingDate),
                    token
                );
                if (filings.Count != 0)
                {
                    using var archive = new Realtime13FArchiveBuilder().Build(filings);
                    if (
                        await importer.RecordLate(
                            archive,
                            filings.Select(f => f.AccessionNumber).ToHashSet(),
                            min,
                            token
                        ) > 0
                    )
                        continue;
                }
                deferred = true;
                logger.LogWarning(
                    "Late 13F book returned no matching evidence; retrying next sweep"
                );
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                deferred = true;
                logger.LogWarning(
                    "Late 13F book deferred until the next sweep ({Failure})",
                    error.GetType().Name
                );
            }
        }
        // Advance over attempts, including an entirely empty or unreadable page. The next
        // sweep starts from the beginning and finds every source still missing evidence.
        token.ThrowIfCancellationRequested();
        _progress.RealtimeAfter =
            deferred || rows.Count == RealtimeBatch
                ? (rows[^1].FilingDate, rows[^1].AccessionNumber)
                : null;
        return rows.Count == RealtimeBatch;
    }

    internal async Task<bool> Reconcile(CancellationToken token)
    {
        var enforce = importer.EnforcesLatePositions;
        var before = DateTime.UtcNow.AddHours(-12);
        var due = await db.Set<LateCusipPosition>()
            .AsNoTracking()
            .Where(p =>
                p.IsLate
                && p.SupersededBy == null
                && (enforce || !p.IsApplied)
                && db.Set<CommonStocks.Data.Models.EquityIssuerCusipAlias>()
                    .Any(a =>
                        a.EquityIssuerId == p.EquityIssuerId
                        && a.Cusip == p.Cusip
                        && a.ProofKind != null
                        && a.ProofKind != CommonStocks.Data.Models.CusipHandoverProof.SameNumber
                    )
                && (
                    p.CheckedAt < before
                    || (enforce && !p.IsApplied)
                    || db.Set<CommonStocks.Data.Models.LateCusipSeries>()
                        .Any(s =>
                            s.EquityIssuerId == p.EquityIssuerId
                            && s.Cusip == p.Cusip
                            && s.IsConverted
                            && s.IsActive
                            && (s.Id != p.SeriesId || s.DecisionVersion != p.DecisionVersion)
                        )
                )
                // A pending replay may predate a breach. Withdraw the active observation
                // immediately, then let its absence prevent repeated resets of the same retry.
                && (
                    !enforce
                    || !db.Set<HoldingsLateRecoveryFiling>()
                        .Any(link =>
                            link.EquityIssuerId == p.EquityIssuerId
                            && link.AccessionNumber == p.AccessionNumber
                        )
                    || (
                        (!p.IsApplied || p.PublishedShares > 0)
                        && db.Set<InstitutionalHolding>()
                            .Any(h =>
                                h.AccessionNumber == p.AccessionNumber
                                && h.EquityIssuerId == p.EquityIssuerId
                                && h.FilingType == FilingType.Form13F
                                && h.ShareType == ShareType.Shares
                                && h.OptionType == null
                                && h.ReportDate == p.ReportDate
                                && (
                                    h.Cusip.ToUpper() == p.Cusip
                                    || h.Cusip.ToUpper() == p.StoredCusip
                                    || h.Cusip.ToUpper() == p.LiveCusip
                                )
                            )
                        && db.Set<CommonStocks.Data.Models.LateCusipSeries>()
                            .Any(s =>
                                s.IsActive
                                && s.IsConverted
                                && s.EquityIssuerId == p.EquityIssuerId
                                && s.Cusip == p.Cusip
                                && db.Set<Sec.Data.Models.LateCusipQuarter>()
                                    .Where(q =>
                                        q.SeriesId == s.Id
                                        && q.ReportDate <= p.ReportDate
                                        && (s.StopsBefore == null || q.ReportDate < s.StopsBefore)
                                    )
                                    .OrderByDescending(q => q.ReportDate)
                                    .Select(q => q.NearestIsHeld)
                                    .FirstOrDefault()
                            )
                    )
                )
            )
            .OrderBy(p => p.CheckedAt)
            .ThenBy(p => p.ReportDate)
            .ThenBy(p => p.FilingDate)
            .ThenBy(p => p.AccessionNumber)
            .Take(BatchSize)
            .Select(p => new { p.Id, p.EquityIssuerId })
            .ToListAsync(token);
        var queued = 0;
        foreach (var group in due.GroupBy(item => item.EquityIssuerId))
        {
            db.ChangeTracker.Clear();
            var issuers = new EquityIssuerRepository(db);
            // Recovery may remove a position. It takes identity before issuer, never a book
            // lock. The ordinary importer takes book then issuer and never asks for identity.
            await using var tx = enforce
                ? await issuers.BeginCusipIdentityWrite(token)
                : await db.Database.BeginTransactionAsync(token);
            await issuers.LockIssuersForNoKeyUpdate([group.Key], token);
            var ids = group.Select(item => item.Id).ToArray();
            var watches = await LateWatch.Load(db, [group.Key], token);
            var positions = await db.Set<LateCusipPosition>()
                .Where(p =>
                    ids.Contains(p.Id)
                    && p.EquityIssuerId == group.Key
                    && p.IsLate
                    && p.SupersededBy == null
                    && (enforce || !p.IsApplied)
                )
                .ToListAsync(token);
            var accessions = positions.Select(row => row.AccessionNumber).Distinct().ToList();
            var companions = await db.Set<LateCusipPosition>()
                .AsNoTracking()
                .Where(p =>
                    accessions.Contains(p.AccessionNumber)
                    && p.EquityIssuerId == group.Key
                    && !p.IsLate
                    && p.SupersededBy == null
                )
                .ToDictionaryAsync(p => (p.AccessionNumber, p.Cusip), token);
            var changed = new HashSet<string>();
            foreach (var period in positions.GroupBy(p => p.ReportDate).OrderBy(g => g.Key))
            {
                var evidence = await LatePositionEvidence.Load(
                    db,
                    watches.Values,
                    period.Key,
                    period.Select(p => p.FilerCik).Distinct().ToList(),
                    enforce,
                    token
                );
                foreach (var position in period)
                {
                    position.CheckedAt = DateTime.UtcNow;
                    var watch = watches.GetValueOrDefault(position.Cusip);
                    if (watch == null || !watch.Late(position.ReportDate))
                    {
                        // New evidence makes the shares ordinary ones, which the import publishes as
                        // filed. The replay retires a decision that was applied; one that was only
                        // recorded withheld nothing and ends here, as the replay would end it.
                        if (!position.IsApplied)
                        {
                            position.SupersededBy = position.AccessionNumber;
                            position.SupersededByAddition = null;
                        }
                        else if (changed.Add(position.AccessionNumber))
                            await Recover(position, held: false, token);
                        continue;
                    }
                    var revised = (LateCusipPosition)db.Entry(position).CurrentValues.ToObject();
                    evidence.Judge(revised, watch);
                    var companion = companions.GetValueOrDefault(
                        (position.AccessionNumber, revised.LiveCusip)
                    );
                    var companionChanged = false;
                    if (companion != null)
                    {
                        var previous = (companion.InDollars, companion.PublishedFiledValue);
                        LatePositionRule.Pair(revised, companion);
                        companionChanged =
                            previous != (companion.InDollars, companion.PublishedFiledValue);
                        if (!enforce && companionChanged && !companion.IsApplied)
                            db.Update(companion);
                    }
                    if (!enforce)
                        db.Entry(position).CurrentValues.SetValues(revised);
                    else if (
                        companionChanged
                        || !position.IsApplied
                        || revised.Reason != position.Reason
                        || revised.SeriesId != position.SeriesId
                        || revised.LiveCusip != position.LiveCusip
                        || revised.PublishedShares != position.PublishedShares
                        || revised.PublishedFiledValue != position.PublishedFiledValue
                        || revised.CarriesOffPrice != position.CarriesOffPrice
                        || revised.LivePrice != position.LivePrice
                        || revised.PriorPrice != position.PriorPrice
                    )
                    {
                        if (
                            changed.Add(position.AccessionNumber)
                            || revised.Reason == LatePositionReason.Held
                        )
                            await Recover(
                                position,
                                revised.Reason == LatePositionReason.Held,
                                token
                            );
                    }
                    else
                        // A change in another quarter need not cause a replay of an identical decision.
                        position.DecisionVersion = revised.DecisionVersion;
                }
                // A later quarter inherits the result of the earlier one in this transaction.
                await db.SaveChangesAsync(token);
            }
            await tx.CommitAsync(token);
            if (changed.Count > 0)
            {
                queued += changed.Count;
                signal.RequestRecovery();
            }
        }
        logger.LogInformation(
            "Late 13F evidence: {Checked} legs checked, {Queued} recoveries",
            due.Count,
            queued
        );
        return due.Count == BatchSize;
    }

    private async Task Recover(LateCusipPosition row, bool held, CancellationToken token)
    {
        var existing = await db.Set<InstitutionalHolding>()
            .AsNoTracking()
            .Where(h =>
                h.FilingType == FilingType.Form13F
                && h.ReportDate == row.ReportDate
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
                && h.EquityIssuerId == row.EquityIssuerId
                && h.AccessionNumber == row.AccessionNumber
                && (
                    h.Cusip.ToUpper() == row.Cusip
                    || h.Cusip.ToUpper() == row.StoredCusip
                    || h.Cusip.ToUpper() == row.LiveCusip
                )
            )
            .ToListAsync(token);
        if (held && existing.Count > 0 && (!row.IsApplied || row.PublishedShares > 0))
        {
            var ids = existing.Select(h => h.Id).ToArray();
            await db.Set<InstitutionalHolding>()
                .Where(h => ids.Contains(h.Id))
                .ExecuteDeleteAsync(token);
            await HoldingsRollupRefresher.WithdrawFromFilings(
                db,
                existing
                    .Select(h => new HoldingsRollupRefresher.WithdrawnPosition(
                        h.AccessionNumber,
                        h.InstitutionalHolderId,
                        h.FilingDate,
                        h.ReportDate,
                        h.IsAmendment,
                        h.FilingType,
                        h.Value
                    ))
                    .ToList(),
                token
            );
            await HoldingsRollupRefresher.MarkAumSnapshotsDirty(db, [row.ReportDate], token);
        }

        // An addition can leave the original's accession absent from the surviving holdings.
        // Include archive and realtime bases. Ordered recovery reapplies the rest of the tail.
        var cik = CikNormalizer.Canonicalize(row.FilerCik) ?? row.FilerCik;
        var sources = await db.Set<CusipArchiveFiling>()
            .Where(f =>
                f.FilerCik.TrimStart('0') == cik
                && f.ReportDate == row.ReportDate
                && !f.IsRestated
                && !f.IsAmendment
                && f.FilingDate <= row.FilingDate
            )
            .Select(f => new { f.FilingDate, f.AccessionNumber })
            .Union(
                db.Set<InstitutionalFiling>()
                    .Where(f =>
                        f.InstitutionalHolderId == row.InstitutionalHolderId
                        && f.ReportDate == row.ReportDate
                        && !f.IsAmendment
                        && f.FilingType == FilingType.Form13F
                        && f.FilingDate <= row.FilingDate
                    )
                    .Select(f => new { f.FilingDate, f.AccessionNumber })
            )
            .Union(
                db.Set<LateCusipPosition>()
                    .Where(p =>
                        p.FilerCik.TrimStart('0') == cik
                        && p.ReportDate == row.ReportDate
                        && !p.IsAddition
                        && p.FilingDate <= row.FilingDate
                    )
                    .Select(p => new { p.FilingDate, p.AccessionNumber })
            )
            .ToListAsync(token);
        if (
            row.IsAddition
            && row.DisplacedAccession != null
            && row.DisplacedFilingDate is { } displaced
        )
            sources.Add(new { FilingDate = displaced, AccessionNumber = row.DisplacedAccession });
        var failures = new HoldingsImportFailureRepository(db);
        foreach (
            var source in sources
                .Append(new { row.FilingDate, row.AccessionNumber })
                .Distinct()
                .OrderBy(f => f.FilingDate)
                .ThenBy(f => f.AccessionNumber, StringComparer.Ordinal)
        )
        {
            await failures.EnqueueLate(
                row.EquityIssuerId,
                source.AccessionNumber,
                row.FilerCik,
                source.FilingDate,
                token
            );
        }
    }
}
