using System.Text.Json;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

public partial class HoldingsImportService
{
    internal bool EnforcesLatePositions => _workerOptions.EnforceLateCusipPositions;

    private sealed record LateBatch(
        List<BufferedHoldingRow> Rows,
        HashSet<Guid> Affected,
        bool Corroborated
    );

    // Retain the immutable source parts for both numbers. Their ordinary filing-wide
    // diagnostics still need all the rows before the old count is set aside.
    private static LateBatch Separate(
        List<BufferedHoldingRow> rows,
        ImportContext context,
        bool recording = false
    )
    {
        if (context.Watches.Count == 0)
            return null;
        var eligible = rows.Where(row => row.Source != null && LateWatch.Outright(row.Holding))
            .ToList();
        var affected = new HashSet<Guid>();
        foreach (var row in eligible)
        {
            var h = row.Holding;
            if (
                context.Watches.TryGetValue(h.Cusip, out var watch)
                && watch.IssuerId == h.EquityIssuerId
                && watch.Late(h.ReportDate)
            )
            {
                row.IsLateNumber = true;
                affected.Add(h.EquityIssuerId);
            }
        }
        var selected = eligible
            .Where(row =>
                affected.Contains(row.Holding.EquityIssuerId)
                || context
                    .LiveNumbers[(row.Holding.EquityIssuerId, row.Holding.Cusip.ToUpperInvariant())]
                    .Any(w =>
                        recording
                        || (
                            w.Live(row.Holding.ReportDate) == row.Holding.Cusip.ToUpperInvariant()
                            && !w.Ready(row.Holding.ReportDate)
                        )
                    )
            )
            .ToList();
        if (selected.Count == 0)
            return null;

        var priced = 0;
        var inBand = 0;
        if (affected.Count != 0)
        {
            foreach (
                var group in rows.Where(row =>
                        row.Holding is { ShareType: ShareType.Shares, OptionType: null }
                    )
                    .GroupBy(row => row.Holding.Cusip, StringComparer.OrdinalIgnoreCase)
            )
            {
                if (
                    FilingBasisPrice(group.First().Holding, context) is not > 0
                    || group.Any(row => row.Holding.FiledValue == null)
                )
                    continue;
                var count = group.Sum(row => row.Holding.Shares);
                var value = group.Sum(row => row.Holding.FiledValue);
                var derived = count * FilingBasisPrice(group.First().Holding, context).Value;
                priced++;
                if (HoldingValueSanityGuard.FiledLooksThousandsScaled(derived, count, value))
                    inBand++;
            }
        }
        var corroborated =
            inBand >= HoldingValueFallbackRepairService.MinCorroboratingRows
            && inBand >= HoldingValueFallbackRepairService.CorroborationFraction * priced;
        return new LateBatch(selected, affected, corroborated);
    }

    private async Task<List<SplitBasisCorrection>> RepairSource(
        string accession,
        List<BufferedHoldingRow> rows,
        LateBatch batch,
        ImportContext context,
        CancellationToken token
    )
    {
        var inputs = await LoadSplitBasisInputs(accession, rows, context, token);
        var corrections = RepairFiling(accession, rows, context, _logger, inputs);
        if (batch == null || batch.Affected.Count == 0)
            return corrections;

        // Only the ordinary repairs may correct the live leg. A row they discarded
        // stays in the source evidence but must never reappear in the merged count.
        var kept = rows.Where(row => row.Source != null).ToHashSet();
        foreach (var row in batch.Rows)
            row.Dropped = !row.IsLateNumber && !kept.Contains(row);
        rows.RemoveAll(row =>
            LateWatch.Outright(row.Holding) && batch.Affected.Contains(row.Holding.EquityIssuerId)
        );
        return corrections;
    }

    private static LateCusipPosition Describe(
        List<BufferedHoldingRow> rows,
        ImportContext context,
        bool applied,
        bool corroborated
    )
    {
        var h = rows[0].Holding;
        var parts = rows.Select(row => row.Source).ToList();
        var accession = h.AccessionNumber;
        return new LateCusipPosition
        {
            AccessionNumber = accession,
            Cusip = h.Cusip.ToUpperInvariant(),
            ShareType = h.ShareType,
            OptionType = h.OptionType,
            EquityIssuerId = h.EquityIssuerId,
            InstitutionalHolderId =
                h.InstitutionalHolderId == Guid.Empty ? null : h.InstitutionalHolderId,
            FilerCik = context.Submissions[accession].Cik,
            FilingDate = h.FilingDate,
            ReportDate = h.ReportDate,
            IsAmendment = h.IsAmendment,
            IsAddition = IsNewHoldingsAmendment(accession, context),
            IsApplied = applied,
            RawShares = parts.Sum(part => part.Shares ?? 0),
            SourceComplete =
                parts.All(part => part.Shares > 0) && !rows.Any(part => part.UnreliableCount),
            RawValue =
                parts.All(part => part.Value > 0) || parts.All(part => part.Value == 0)
                    ? parts.Sum(part => part.Value)
                    : null,
            InDollars = h.FilingDate >= FiledValueScale.WholeDollarEffectiveDate,
            UnitCorroborated = corroborated,
            SourceLegs = JsonSerializer.Serialize(parts),
        };
    }

    private static async Task<List<LateCusipPosition>> JudgeLate(
        EquiblesFinancialDbContext db,
        LateBatch batch,
        ImportContext context,
        List<InstitutionalHolding> output,
        bool applied,
        CancellationToken token
    )
    {
        var results = new List<LateCusipPosition>();
        if (batch == null)
            return results;
        var first = batch.Rows[0].Holding;
        var watches = context
            .Watches.Values.Where(w => batch.Affected.Contains(w.IssuerId))
            .ToList();
        var evidence =
            watches.Count == 0
                ? null
                : await LatePositionEvidence.Load(
                    db,
                    watches,
                    first.ReportDate,
                    [context.Submissions[first.AccessionNumber].Cik],
                    applied,
                    token
                );
        foreach (var group in batch.Rows.GroupBy(row => row.Holding.EquityIssuerId))
        {
            var legs = group
                .GroupBy(row => row.Holding.Cusip.ToUpperInvariant())
                .ToDictionary(
                    g => g.Key,
                    g =>
                        g.OrderBy(
                                row => JsonSerializer.Serialize(row.Source),
                                StringComparer.Ordinal
                            )
                            .ToList()
                );
            var decisions = legs.ToDictionary(
                pair => pair.Key,
                pair => Describe(pair.Value, context, applied, batch.Corroborated)
            );
            results.AddRange(decisions.Values);
            foreach (var row in decisions.Values)
            {
                if (
                    context.Watches.TryGetValue(row.Cusip, out var watch)
                    && watch.IssuerId == row.EquityIssuerId
                    && watch.Late(row.ReportDate)
                )
                {
                    row.IsLate = true;
                    evidence.Judge(row, watch);
                    continue;
                }
                row.Reason = batch.Affected.Contains(group.Key)
                    ? LatePositionReason.Companion
                    : LatePositionReason.Reference;
                var kept = legs[row.Cusip].Where(part => !part.Dropped).ToList();
                row.PublishedShares = row.AdjustedShares = kept.Sum(part => part.Holding.Shares);
                row.PublishedFiledValue =
                    kept.Count > 0 && kept.All(part => part.Holding.FiledValue > 0)
                        ? kept.Sum(part => part.Holding.FiledValue)
                        : null;
                row.Repaired =
                    kept.Count != legs[row.Cusip].Count
                    || kept.Any(part =>
                        part.Source.Shares != part.Holding.Shares
                        || (
                            part.Source.Value is > 0
                            && part.Holding.FiledValue
                                != FiledValueScale.ToDollars(
                                    part.Source.Value.Value,
                                    row.FilingDate
                                )
                        )
                    );
            }
            if (!batch.Affected.Contains(group.Key))
                continue;
            foreach (var row in decisions.Values.Where(p => p.IsLate && p.LiveCusip != null))
            {
                if (decisions.TryGetValue(row.LiveCusip, out var live) && !live.IsLate)
                    LatePositionRule.Pair(row, live);
            }

            var combined = new Dictionary<string, InstitutionalHolding>();
            var included = decisions
                .Values.Where(p => p.PublishedShares > 0)
                .OrderBy(p => p.IsLate)
                .ThenBy(p => p.Cusip, StringComparer.Ordinal)
                .ToList();
            var incomplete = included.Any(p => p.PublishedFiledValue == null);
            foreach (var row in included)
            {
                // Allocate rounding by cumulative count in stable source order. The manager
                // quantities must add up to exactly the one adjusted position.
                long raw = 0;
                long assigned = 0;
                foreach (var part in legs[row.Cusip])
                {
                    if (part.Dropped)
                        continue;
                    var h = part.Holding;
                    if (row.IsLate)
                    {
                        raw += part.Source.Shares ?? 0;
                        var through = (long)
                            Math.Round(
                                (decimal)raw / row.RawShares * row.PublishedShares,
                                MidpointRounding.AwayFromZero
                            );
                        h.Shares = part.ManagerEntry.Shares = through - assigned;
                        assigned = through;
                    }
                    h.Cusip = row.Cusip;
                    if (incomplete)
                        h.FiledValue = null;
                    else if (!row.Repaired)
                        h.FiledValue = part.Source.Value * (row.InDollars ? 1 : 1000);
                    Revalue(part, context);
                    row.PublishedValue += h.Value;
                    AddOrMergeHolding(combined, h, part.ManagerEntry);
                }
            }
            var holding = combined.Values.SingleOrDefault();
            if (holding != null)
                output.Add(holding);
            foreach (var row in decisions.Values)
                row.StoredCusip = holding?.Cusip;
        }
        return results;
    }

    private static async Task PrepareLateReplay(
        EquiblesFinancialDbContext db,
        Guid holder,
        DateOnly report,
        string accession,
        DateOnly filed,
        bool addition,
        List<Guid> affected,
        List<LateCusipPosition> book,
        List<LateCusipPosition> decisions,
        List<InstitutionalHolding> output,
        Dictionary<string, InstitutionalHolding> identities,
        Dictionary<string, HashSet<string>> source,
        CancellationToken token
    )
    {
        // Delete a merged observation whole. Retaining its old CUSIP would stamp the withdrawn
        // number back onto a live leg. Later additions own their keys even on an earlier replay.
        var existing = await db.Set<InstitutionalHolding>()
            .AsNoTracking()
            .Where(h =>
                h.InstitutionalHolderId == holder
                && h.ReportDate == report
                && h.FilingType == FilingType.Form13F
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
                && affected.Contains(h.EquityIssuerId)
            )
            .Select(h => new
            {
                h.Id,
                h.EquityIssuerId,
                h.Cusip,
                h.ListedTicker,
                h.FilingDate,
                h.AccessionNumber,
            })
            .ToListAsync(token);
        var remove = new List<Guid>();
        var protectedIssuers = new HashSet<Guid>();
        foreach (var h in existing)
        {
            if (
                h.ListedTicker != null
                && !source.Any(pair =>
                    identities[pair.Key].EquityIssuerId == h.EquityIssuerId
                    && LateWatch.Outright(identities[pair.Key])
                    && pair.Value.Contains(h.Cusip)
                )
            )
                continue;
            var parts = decisions.Where(p => p.EquityIssuerId == h.EquityIssuerId).ToList();
            if (
                h.FilingDate > filed
                || (
                    h.FilingDate == filed && string.CompareOrdinal(h.AccessionNumber, accession) > 0
                )
            )
            {
                protectedIssuers.Add(h.EquityIssuerId);
                foreach (var part in parts)
                {
                    part.SupersededBy = h.AccessionNumber;
                    part.SupersededByAddition = true;
                }
                continue;
            }
            var kept = output.SingleOrDefault(row =>
                LateWatch.Outright(row) && row.EquityIssuerId == h.EquityIssuerId
            );
            if (addition && h.AccessionNumber != accession)
            {
                if (kept == null)
                    continue;
                // Overwriting the last holding can erase the base filing's rollup as well.
                // Keep its replay coordinates before the upsert loses the accession.
                foreach (var part in parts)
                {
                    part.DisplacedAccession = h.AccessionNumber;
                    part.DisplacedFilingDate = h.FilingDate;
                }
            }
            if (kept != null && kept.Cusip == h.Cusip && kept.ListedTicker == h.ListedTicker)
                continue;
            remove.Add(h.Id);
            if (addition && kept == null && h.AccessionNumber == accession)
            {
                var previous = book.FirstOrDefault(p =>
                    p.AccessionNumber == accession
                    && p.EquityIssuerId == h.EquityIssuerId
                    && p.DisplacedAccession != null
                );
                if (previous?.DisplacedFilingDate is { } date)
                    await new HoldingsImportFailureRepository(db).EnqueueLate(
                        h.EquityIssuerId,
                        previous.DisplacedAccession,
                        previous.FilerCik,
                        date,
                        token
                    );
            }
        }
        if (remove.Count > 0)
        {
            await db.Set<InstitutionalHolding>()
                .Where(h => remove.Contains(h.Id))
                .ExecuteDeleteAsync(token);
            await HoldingsRollupRefresher.MarkAumSnapshotsDirty(db, [report], token);
        }
        output.RemoveAll(h => LateWatch.Outright(h) && protectedIssuers.Contains(h.EquityIssuerId));
        foreach (var (key, identity) in identities.Where(p => LateWatch.Outright(p.Value)).ToList())
        {
            if (
                !affected.Contains(identity.EquityIssuerId)
                && !protectedIssuers.Contains(identity.EquityIssuerId)
            )
                continue;
            var kept = output.SingleOrDefault(h => BuildHoldingKey(h) == key);
            if (kept == null)
            {
                identities.Remove(key);
                source.Remove(key);
            }
            else
            {
                identity.Cusip = kept.Cusip;
                source[key] = [kept.Cusip];
            }
        }
    }
}
