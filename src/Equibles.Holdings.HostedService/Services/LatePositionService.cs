using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Models;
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
    ILogger<LatePositionService> logger
)
{
    internal const int BatchSize = 100;
    private const int RealtimeBatch = 10;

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
            watches.Count, watches.Values.Count(w => w.Last == null),
            watches.Values.Count(w => !w.Documented),
            watches.Values.Count(w => w.Documented && !w.Complete), importer.EnforcesLatePositions);
        return more;
    }

    // The absence of the leg is the durable worklist. Read the actual archive, since its filing
    // summary can contain a partial sum and says nothing about discretion or voting authority.
    private async Task<bool> Backfill(
        Dictionary<string, LateWatch> watches, DateTime oldest, DateOnly min, CancellationToken token
    )
    {
        var old = watches.Keys.ToArray();
        var due = await (
            from filing in db.Set<CusipArchiveFiling>()
            join alias in db.Set<CommonStocks.Data.Models.EquityIssuerCusipAlias>()
                on filing.Cusip equals alias.Cusip
            where old.Contains(filing.Cusip) && filing.ReportDate >= min && filing.Shares != null
                && (alias.LastSettledOn == null || filing.ReportDate > alias.LastSettledOn)
                && !db.Set<LateCusipPosition>().Any(p =>
                    p.AccessionNumber == filing.AccessionNumber && p.Cusip == filing.Cusip
                    && p.EquityIssuerId == alias.EquityIssuerId)
            orderby filing.FilingDate, filing.AccessionNumber
            select new { filing.AccessionNumber, filing.FilingDate, filing.Cusip, filing.ReportDate }
        ).Take(BatchSize).ToListAsync(token);
        if (due.Count == 0)
            return false;
        var periods = HoldingsDataSetClient.GetDataSetFileNames(oldest.AddYears(-1))
            .Select(name => (Name: name, End: Holdings13FRealtimeWorker.ParseDataSetEndDate(name)))
            .OrderBy(x => x.End).ToList();
        var next = periods.FirstOrDefault(x => x.End >= due[0].FilingDate);
        if (next.Name == null)
            return false;
        var requested = due.Where(f => f.FilingDate <= next.End)
            .Select(f => f.AccessionNumber).ToHashSet();
        using var archive = await archives.DownloadDataSet(next.Name, token);
        var count = await importer.RecordLate(archive, requested, min, token);
        logger.LogInformation(
            "Late 13F backfill: {Recorded} source legs, {BeforeSettlement} filed before settlement",
            count, due.Count(f => f.FilingDate < watches[f.Cusip].Last));
        return count > 0 && (due.Count == BatchSize || due.Any(f => f.FilingDate > next.End));
    }

    // A surviving live CUSIP can hide the old component of a merged realtime position.
    // Read the complete submission through the normal source reader, without ingesting it.
    private async Task<bool> ReadRealtime(
        Dictionary<string, LateWatch> watches, DateOnly min, CancellationToken token
    )
    {
        var ids = watches.Values.Select(w => w.IssuerId).Distinct().ToList();
        var newest = await db.Set<CusipArchiveRead>().MaxAsync(r => (DateOnly?)r.ReadThrough, token);
        var since = newest ?? min;
        var rows = await db.Set<InstitutionalHolding>()
            .Where(h => h.FilingType == FilingType.Form13F && h.ShareType == ShareType.Shares
                && h.OptionType == null && h.FilingDate > since && h.ReportDate >= min
                && ids.Contains(h.EquityIssuerId)
                && db.Set<ProcessedFiling>().Any(f => f.AccessionNumber == h.AccessionNumber)
                && !db.Set<LateCusipPosition>().Any(p =>
                    p.AccessionNumber == h.AccessionNumber && p.EquityIssuerId == h.EquityIssuerId))
            .Select(h => new { h.AccessionNumber, h.InstitutionalHolder.Cik, h.FilingDate, h.IsAmendment })
            .Distinct().OrderBy(f => f.FilingDate).ThenBy(f => f.AccessionNumber)
            .Take(RealtimeBatch).ToListAsync(token);
        foreach (var row in rows)
        {
            var filing = await realtime.ParseFiling(new EdgarDailyIndexEntry
            {
                AccessionNumber = row.AccessionNumber,
                Cik = row.Cik,
                DateFiled = row.FilingDate,
                FormType = row.IsAmendment ? "13F-HR/A" : "13F-HR",
            }, token);
            if (filing == null)
                continue;
            using var archive = new Realtime13FArchiveBuilder().Build([filing]);
            await importer.RecordLate(archive, new HashSet<string> { row.AccessionNumber }, min, token);
        }
        return rows.Count == RealtimeBatch;
    }

    internal async Task<bool> Reconcile(CancellationToken token)
    {
        var enforce = importer.EnforcesLatePositions;
        var before = DateTime.UtcNow.AddHours(-12);
        var due = await db.Set<LateCusipPosition>().AsNoTracking()
            .Where(p => p.IsLate && p.SupersededBy == null && (enforce || !p.IsApplied)
                && (p.CheckedAt < before || (enforce && !p.IsApplied)
                    || db.Set<CommonStocks.Data.Models.LateCusipSeries>().Any(s =>
                        s.EquityIssuerId == p.EquityIssuerId && s.Cusip == p.Cusip && s.IsConverted
                        && s.IsActive && (s.Id != p.SeriesId || s.DecisionVersion != p.DecisionVersion)))
                && (!enforce || !db.Set<HoldingsLateRecoveryFiling>().Any(link =>
                    link.EquityIssuerId == p.EquityIssuerId && link.AccessionNumber == p.AccessionNumber)))
            .OrderBy(p => p.CheckedAt).ThenBy(p => p.ReportDate).ThenBy(p => p.FilingDate)
            .ThenBy(p => p.AccessionNumber).Take(BatchSize)
            .Select(p => new { p.Id, p.EquityIssuerId }).ToListAsync(token);
        var queued = 0;
        foreach (var item in due)
        {
            db.ChangeTracker.Clear();
            var issuers = new EquityIssuerRepository(db);
            // Recovery may remove a position. It takes identity before issuer, never a book
            // lock. The ordinary importer takes book then issuer and never asks for identity.
            await using var tx = enforce ? await issuers.BeginCusipIdentityWrite(token)
                : await db.Database.BeginTransactionAsync(token);
            await issuers.LockIssuersForNoKeyUpdate([item.EquityIssuerId], token);
            var position = await db.Set<LateCusipPosition>()
                .SingleOrDefaultAsync(p => p.Id == item.Id && p.EquityIssuerId == item.EquityIssuerId
                    && p.SupersededBy == null, token);
            if (position == null || (!enforce && position.IsApplied))
                continue;
            var watches = await LateWatch.Load(db, [item.EquityIssuerId], token);
            var watch = watches.GetValueOrDefault(position.Cusip);
            position.CheckedAt = DateTime.UtcNow;
            var changed = false;
            if (watch != null && watch.Late(position.ReportDate))
            {
                var evidence = await LatePositionEvidence.Load(db, [watch], position.ReportDate,
                    position.FilerCik, enforce, token);
                var revised = (LateCusipPosition)db.Entry(position).CurrentValues.ToObject();
                evidence.Judge(revised, watch);
                var companion = await db.Set<LateCusipPosition>().AsNoTracking()
                    .SingleOrDefaultAsync(p => p.AccessionNumber == position.AccessionNumber
                        && p.Cusip == revised.LiveCusip && p.EquityIssuerId == position.EquityIssuerId
                        && !p.IsLate && p.SupersededBy == null, token);
                if (companion != null && LatePositionRule.Duplicate(revised, companion))
                {
                    revised.Reason = LatePositionReason.Duplicate;
                    revised.PublishedShares = 0;
                    revised.PublishedFiledValue = null;
                }
                if (!enforce)
                    db.Entry(position).CurrentValues.SetValues(revised);
                else if (!position.IsApplied || revised.Reason != position.Reason
                    || revised.SeriesId != position.SeriesId
                    || revised.DecisionVersion != position.DecisionVersion
                    || revised.PublishedShares != position.PublishedShares
                    || revised.PublishedFiledValue != position.PublishedFiledValue
                    || revised.CarriesOffPrice != position.CarriesOffPrice
                    || revised.LivePrice != position.LivePrice || revised.PriorPrice != position.PriorPrice)
                {
                    changed = await Recover(position, revised.Reason == LatePositionReason.Held, token);
                }
            }
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
            if (changed)
            {
                queued++;
                signal.RequestRecovery();
            }
        }
        logger.LogInformation("Late 13F evidence: {Checked} legs checked, {Queued} recoveries",
            due.Count, queued);
        return due.Count == BatchSize;
    }

    private async Task<bool> Recover(LateCusipPosition row, bool held, CancellationToken token)
    {
        var existing = await db.Set<InstitutionalHolding>().AsNoTracking()
            .Where(h => h.FilingType == FilingType.Form13F && h.ReportDate == row.ReportDate
                && h.ShareType == ShareType.Shares && h.OptionType == null
                && h.EquityIssuerId == row.EquityIssuerId && h.AccessionNumber == row.AccessionNumber
                && (h.Cusip.ToUpper() == row.Cusip || h.Cusip.ToUpper() == row.StoredCusip
                    || h.Cusip.ToUpper() == row.LiveCusip))
            .ToListAsync(token);
        if (held && existing.Count > 0 && (!row.IsApplied || row.PublishedShares > 0))
        {
            var ids = existing.Select(h => h.Id).ToArray();
            await db.Set<InstitutionalHolding>().Where(h => ids.Contains(h.Id)).ExecuteDeleteAsync(token);
            await HoldingsRollupRefresher.WithdrawFromFilings(db, existing.Select(h =>
                new HoldingsRollupRefresher.WithdrawnPosition(h.AccessionNumber, h.InstitutionalHolderId,
                    h.FilingDate, h.ReportDate, h.IsAmendment, h.FilingType, h.Value)).ToList(), token);
            await HoldingsRollupRefresher.MarkAumSnapshotsDirty(db, [row.ReportDate], token);
        }

        // An addition can leave the original's accession absent from the surviving holdings.
        // Include archive and realtime bases. Ordered recovery reapplies the rest of the tail.
        var cik = CikNormalizer.Canonicalize(row.FilerCik) ?? row.FilerCik;
        var sources = await db.Set<CusipArchiveFiling>()
            .Where(f => f.FilerCik.TrimStart('0') == cik && f.ReportDate == row.ReportDate
                && !f.IsRestated && !f.IsAmendment && f.FilingDate <= row.FilingDate)
            .Select(f => new { f.FilingDate, f.AccessionNumber })
            .Union(db.Set<InstitutionalFiling>().Where(f =>
                f.InstitutionalHolderId == row.InstitutionalHolderId && f.ReportDate == row.ReportDate
                && !f.IsAmendment && f.FilingType == FilingType.Form13F && f.FilingDate <= row.FilingDate)
                .Select(f => new { f.FilingDate, f.AccessionNumber }))
            .Union(db.Set<LateCusipPosition>().Where(p =>
                p.FilerCik.TrimStart('0') == cik && p.ReportDate == row.ReportDate && !p.IsAddition
                && p.FilingDate <= row.FilingDate)
                .Select(p => new { p.FilingDate, p.AccessionNumber }))
            .ToListAsync(token);
        var failures = new HoldingsImportFailureRepository(db);
        foreach (var source in sources.Append(new { row.FilingDate, row.AccessionNumber })
            .Distinct().OrderBy(f => f.FilingDate).ThenBy(f => f.AccessionNumber, StringComparer.Ordinal))
        {
            await failures.EnqueueLate(row.EquityIssuerId, source.AccessionNumber, row.FilerCik,
                source.FilingDate, token);
        }
        return true;
    }
}
