using System.IO.Compression;
using System.Text.Json;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using static Equibles.Holdings.HostedService.Services.HoldingsParsingHelper;

namespace Equibles.Holdings.HostedService.Services;

public partial class HoldingsImportService
{
    internal bool EnforcesLatePositions => _workerOptions.EnforceLateCusipPositions;

    private sealed record LateBatch(
        List<BufferedHoldingRow> Rows,
        HashSet<Guid> Affected,
        bool Corroborated
    );

    // Keep both numbers out of every price-based repair. Otherwise a fabricated count could
    // validate itself against the very same price and a split could move the count twice.
    private static LateBatch Separate(
        List<BufferedHoldingRow> rows, ImportContext context, bool recording = false
    )
    {
        if (context.Watches.Count == 0)
            return null;
        var eligible = rows.Where(row => row.Source != null && LateWatch.Outright(row.Holding)).ToList();
        var affected = eligible.Where(row =>
            context.Watches.TryGetValue(row.Holding.Cusip, out var watch)
            && watch.IssuerId == row.Holding.EquityIssuerId && watch.Late(row.Holding.ReportDate))
            .Select(row => row.Holding.EquityIssuerId).ToHashSet();
        var selected = eligible.Where(row => affected.Contains(row.Holding.EquityIssuerId)
            || context.LiveNumbers[(row.Holding.EquityIssuerId, row.Holding.Cusip.ToUpperInvariant())]
                .Any(w => recording || (w.Live(row.Holding.ReportDate) == row.Holding.Cusip.ToUpperInvariant()
                    && !w.Ready(row.Holding.ReportDate))))
            .ToList();
        if (selected.Count == 0)
            return null;

        var priced = 0;
        var inBand = 0;
        if (affected.Count != 0)
        {
            foreach (var group in rows.Where(row => row.Holding is
                { ShareType: ShareType.Shares, OptionType: null }).GroupBy(row => row.Holding.Cusip,
                    StringComparer.OrdinalIgnoreCase))
            {
                if (FilingBasisPrice(group.First().Holding, context) is not > 0
                    || group.Any(row => row.Holding.FiledValue == null))
                    continue;
                var count = group.Sum(row => row.Holding.Shares);
                var value = group.Sum(row => row.Holding.FiledValue);
                var derived = count * FilingBasisPrice(group.First().Holding, context).Value;
                priced++;
                if (HoldingValueSanityGuard.FiledLooksThousandsScaled(derived, count, value))
                    inBand++;
            }
        }
        var corroborated = inBand >= HoldingValueFallbackRepairService.MinCorroboratingRows
            && inBand >= HoldingValueFallbackRepairService.CorroborationFraction * priced;
        rows.RemoveAll(row => LateWatch.Outright(row.Holding)
            && affected.Contains(row.Holding.EquityIssuerId));
        return new LateBatch(selected, affected, corroborated);
    }

    private static LateCusipPosition Describe(
        List<BufferedHoldingRow> rows, ImportContext context, bool applied, bool corroborated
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
            InstitutionalHolderId = h.InstitutionalHolderId == Guid.Empty ? null : h.InstitutionalHolderId,
            FilerCik = context.Submissions[accession].Cik,
            FilingDate = h.FilingDate,
            ReportDate = h.ReportDate,
            IsAmendment = h.IsAmendment,
            IsAddition = IsNewHoldingsAmendment(accession, context),
            IsApplied = applied,
            RawShares = parts.Sum(part => part.Shares ?? 0),
            SourceComplete = parts.All(part => part.Shares > 0),
            RawValue = parts.All(part => part.Value.HasValue) ? parts.Sum(part => part.Value) : null,
            InDollars = h.FilingDate >= FiledValueScale.WholeDollarEffectiveDate,
            UnitCorroborated = corroborated,
            SourceLegs = JsonSerializer.Serialize(parts),
        };
    }

    private static async Task<List<LateCusipPosition>> JudgeLate(
        EquiblesFinancialDbContext db, LateBatch batch, ImportContext context,
        List<InstitutionalHolding> output, bool applied, CancellationToken token
    )
    {
        var results = new List<LateCusipPosition>();
        if (batch == null)
            return results;
        var first = batch.Rows[0].Holding;
        var watches = context.Watches.Values.Where(w => batch.Affected.Contains(w.IssuerId)).ToList();
        var evidence = watches.Count == 0 ? null : await LatePositionEvidence.Load(
            db, watches, first.ReportDate, [context.Submissions[first.AccessionNumber].Cik], applied, token);
        foreach (var group in batch.Rows.GroupBy(row => row.Holding.EquityIssuerId))
        {
            var legs = group.GroupBy(row => row.Holding.Cusip.ToUpperInvariant())
                .ToDictionary(g => g.Key, g => g.OrderBy(row => JsonSerializer.Serialize(row.Source),
                    StringComparer.Ordinal).ToList());
            var decisions = legs.ToDictionary(pair => pair.Key,
                pair => Describe(pair.Value, context, applied, batch.Corroborated));
            results.AddRange(decisions.Values);
            foreach (var row in decisions.Values)
            {
                if (context.Watches.TryGetValue(row.Cusip, out var watch)
                    && watch.IssuerId == row.EquityIssuerId && watch.Late(row.ReportDate))
                {
                    row.IsLate = true;
                    evidence.Judge(row, watch);
                    continue;
                }
                row.Reason = batch.Affected.Contains(group.Key)
                    ? LatePositionReason.Companion : LatePositionReason.Reference;
                row.PublishedShares = row.AdjustedShares = row.RawShares;
                row.PublishedFiledValue = row.RawValue is > 0
                    && FiledValueScale.ToDollars(row.RawValue.Value, row.FilingDate) <= long.MaxValue
                    && legs[row.Cusip].All(part => part.Source.Value is > 0)
                    ? (long)FiledValueScale.ToDollars(row.RawValue.Value, row.FilingDate) : null;
            }
            if (!batch.Affected.Contains(group.Key))
                continue;
            foreach (var row in decisions.Values.Where(p => p.IsLate && p.LiveCusip != null))
            {
                if (decisions.TryGetValue(row.LiveCusip, out var live)
                    && !live.IsLate && LatePositionRule.Duplicate(row, live))
                {
                    row.Reason = LatePositionReason.Duplicate;
                    row.PublishedShares = 0;
                    row.PublishedFiledValue = null;
                }
            }

            var combined = new Dictionary<string, InstitutionalHolding>();
            var included = decisions.Values.Where(p => p.PublishedShares > 0)
                .OrderBy(p => p.IsLate).ThenBy(p => p.Cusip, StringComparer.Ordinal).ToList();
            var incomplete = included.Any(p => p.PublishedFiledValue == null);
            foreach (var row in included)
            {
                // Allocate rounding by cumulative count in stable source order. The manager
                // quantities must add up to exactly the one adjusted position.
                long raw = 0;
                long assigned = 0;
                foreach (var part in legs[row.Cusip])
                {
                    var h = part.Holding;
                    raw += part.Source.Shares ?? 0;
                    var through = row.RawShares > 0
                        ? (long)Math.Round((decimal)raw / row.RawShares * row.PublishedShares,
                            MidpointRounding.AwayFromZero) : 0;
                    h.Shares = part.ManagerEntry.Shares = through - assigned;
                    assigned = through;
                    h.Cusip = row.Cusip;
                    h.FiledValue = incomplete ? null :
                        part.Source.Value * (row.InDollars ? 1 : 1000);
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
        EquiblesFinancialDbContext db, Guid holder, DateOnly report, string accession,
        DateOnly filed, List<Guid> affected, HashSet<Guid> protectedIssuers,
        List<InstitutionalHolding> output, Dictionary<string, InstitutionalHolding> identities,
        Dictionary<string, HashSet<string>> source, CancellationToken token
    )
    {
        // Delete a merged observation whole. Retaining its old CUSIP would stamp the withdrawn
        // number back onto a live leg. Later additions own their keys even on an earlier replay.
        var existing = await db.Set<InstitutionalHolding>().AsNoTracking()
            .Where(h => h.InstitutionalHolderId == holder && h.ReportDate == report
                && h.FilingType == FilingType.Form13F && h.ShareType == ShareType.Shares
                && h.OptionType == null && affected.Contains(h.EquityIssuerId))
            .Select(h => new { h.Id, h.EquityIssuerId, h.Cusip, h.ListedTicker,
                h.FilingDate, h.AccessionNumber }).ToListAsync(token);
        var remove = new List<Guid>();
        foreach (var h in existing)
        {
            if (h.ListedTicker != null && !source.Any(pair =>
                identities[pair.Key].EquityIssuerId == h.EquityIssuerId
                && LateWatch.Outright(identities[pair.Key]) && pair.Value.Contains(h.Cusip)))
                continue;
            if (h.FilingDate > filed || (h.FilingDate == filed
                && string.CompareOrdinal(h.AccessionNumber, accession) > 0))
                protectedIssuers.Add(h.EquityIssuerId);
            else if (!protectedIssuers.Contains(h.EquityIssuerId)
                && !output.Any(row => LateWatch.Outright(row) && row.EquityIssuerId == h.EquityIssuerId
                    && row.Cusip == h.Cusip && row.ListedTicker == h.ListedTicker))
                remove.Add(h.Id);
        }
        if (remove.Count > 0)
        {
            await db.Set<InstitutionalHolding>().Where(h => remove.Contains(h.Id))
                .ExecuteDeleteAsync(token);
            await HoldingsRollupRefresher.MarkAumSnapshotsDirty(db, [report], token);
        }
        output.RemoveAll(h => LateWatch.Outright(h) && protectedIssuers.Contains(h.EquityIssuerId));
        foreach (var (key, identity) in identities.Where(p => LateWatch.Outright(p.Value)).ToList())
        {
            if (!affected.Contains(identity.EquityIssuerId)
                && !protectedIssuers.Contains(identity.EquityIssuerId))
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
