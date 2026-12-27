using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>A bounded set of exact numbers for one book, read again after the issuer locks.</summary>
internal sealed class LatePositionEvidence
{
    private ILookup<Guid, LateCusipQuarter> _quarters;
    private ILookup<Guid, StockSplit> _splits;
    private ILookup<(string, DateOnly), Observation> _prices;
    private ILookup<string, Observation> _history;
    private ILookup<(Guid, string), LateCusipPosition> _prior;

    private sealed record Observation(
        string Cusip, string Cik, DateOnly Report, DateOnly Filed, string Accession,
        long Shares, long? Value, bool Withheld
    )
    {
        public decimal? Price => Shares > 0
            ? new LateCusipHolding(Shares, Value ?? 0, Filed >= FiledValueScale.WholeDollarEffectiveDate).Price
            : null;
    }

    internal static async Task<LatePositionEvidence> Load(
        EquiblesFinancialDbContext db, IReadOnlyCollection<LateWatch> watches,
        DateOnly report, string cik, bool applied, CancellationToken token
    )
    {
        var ids = watches.Select(w => w.Series?.Id).OfType<Guid>().ToList();
        var issuers = watches.Select(w => w.IssuerId).Distinct().ToList();
        var previous = UnrecordedCusipRule.QuarterEndBefore(report);
        var old = watches.Select(w => w.Cusip).ToList();
        var numbers = watches.SelectMany(w => new[] { w.Live(report), w.Live(previous), w.Cusip })
            .OfType<string>().Distinct().ToList();
        var quarters = await db.Set<LateCusipQuarter>().AsNoTracking()
            .Where(q => ids.Contains(q.SeriesId) && q.ReportDate <= report)
            .ToListAsync(token);
        var splits = await StockSplitQueries.EffectiveForIssuers(db, issuers, report)
            .AsNoTracking().ToListAsync(token);
        var canonical = CikNormalizer.Canonicalize(cik) ?? cik;
        var archive = await db.Set<CusipArchiveFiling>().AsNoTracking()
            .Where(f => !f.IsRestated && numbers.Contains(f.Cusip)
                && (f.ReportDate == report || f.ReportDate == previous
                    || (old.Contains(f.Cusip) && f.ReportDate < report
                        && f.FilerCik.TrimStart('0') == canonical)))
            .ToListAsync(token);
        var observations = await db.Set<LateCusipPosition>().AsNoTracking()
            .Where(p => p.SupersededBy == null && numbers.Contains(p.Cusip)
                && (p.ReportDate == report || p.ReportDate == previous
                    || (p.FilerCik.TrimStart('0') == canonical && p.ReportDate < report))
                && (!applied || p.IsApplied))
            .ToListAsync(token);

        // A filing can arrive both in realtime and in the archive. One filer contributes at
        // most one price. A partial filing can exclude its filer, but cannot supply a price.
        var readings = archive.Select(f => new Observation(
                f.Cusip, CikNormalizer.Canonicalize(f.FilerCik) ?? f.FilerCik,
                f.ReportDate, f.FilingDate, f.AccessionNumber, f.Shares ?? 0,
                f.PositionsRead ? f.FiledValue : null, false))
            .Where(f => f.Shares > 0)
            .Concat(observations.Select(p => new Observation(
                p.Cusip, CikNormalizer.Canonicalize(p.FilerCik) ?? p.FilerCik,
                p.ReportDate, p.FilingDate, p.AccessionNumber, p.RawShares,
                p.SourceComplete ? p.RawValue : null, p.IsLate && p.PublishedShares == 0)))
            .GroupBy(f => (f.Cusip, f.Report, f.Cik))
            .Select(g => g.OrderBy(f => f.Filed).ThenBy(f => f.Accession, StringComparer.Ordinal).Last())
            .ToList();
        return new LatePositionEvidence
        {
            _quarters = quarters.ToLookup(q => q.SeriesId),
            _splits = splits.ToLookup(s => s.EquityIssuerId),
            _prices = readings.ToLookup(f => (f.Cusip, f.Report)),
            _history = readings.Where(f => f.Cik == canonical).ToLookup(f => f.Cusip),
            _prior = observations.Where(p => p.IsLate
                && (CikNormalizer.Canonicalize(p.FilerCik) ?? p.FilerCik) == canonical)
                .ToLookup(p => (p.EquityIssuerId, p.Cusip)),
        };
    }

    internal void Judge(LateCusipPosition row, LateWatch watch)
    {
        row.SeriesId = watch.Series?.Id;
        row.DecisionVersion = watch.Series?.DecisionVersion;
        row.EquitySecurityId = watch.SecurityId;
        row.LiveCusip = watch.Live(row.ReportDate);
        var cik = CikNormalizer.Canonicalize(row.FilerCik) ?? row.FilerCik;
        var prior = _prior[(watch.IssuerId, watch.Cusip)]
            .Where(p => p.ReportDate < row.ReportDate)
            .OrderByDescending(p => p.ReportDate).ThenByDescending(p => p.FilingDate)
            .ThenByDescending(p => p.AccessionNumber, StringComparer.Ordinal).FirstOrDefault();
        var quarter = _quarters[watch.Series?.Id ?? Guid.Empty]
            .Where(q => q.ReportDate <= row.ReportDate && watch.Ready(q.ReportDate))
            .MaxBy(q => q.ReportDate);
        var live = Median(row.LiveCusip, row.ReportDate, watch.Cusip, cik);
        if (quarter?.ReportDate == row.ReportDate && quarter.LiveCusip == row.LiveCusip
            && quarter.LivePriceFilers >= 3 && row.LiveCusip != null)
            live ??= quarter.LivePrice;

        var previous = UnrecordedCusipRule.QuarterEndBefore(row.ReportDate);
        var priorNumber = watch.Late(previous) ? watch.Live(previous) : watch.Cusip;
        var priorPrice = Median(priorNumber, previous,
            priorNumber == watch.Cusip ? null : watch.Cusip, cik);
        var events = LateCusipQuarterService.ReadSplitEvents(
            _splits[watch.IssuerId].ToList(), watch.ListingId);
        foreach (var split in events.Where(s => s.EffectiveDate > previous))
            priorPrice = split.Ratio is > 0 ? priorPrice / split.Ratio : null;
        var relevant = events.Where(s => s.EffectiveDate > watch.Last
                || s.EffectiveDate > watch.Series?.QuarterBefore)
            .OrderBy(s => s.EffectiveDate).ToList();
        var frozen = relevant.Count == 0 ? null : _history[watch.Cusip]
            .Where(f => f.Report < relevant[0].EffectiveDate && !f.Withheld)
            .MaxBy(f => f.Report)?.Shares;
        LatePositionRule.Judge(row, new LatePositionRule.Evidence(
            watch.Complete, quarter?.NearestIsHeld == true, watch.Ready(row.ReportDate),
            live, priorPrice, relevant, frozen, watch.ReceiptRatio, prior?.CarriesOffPrice == true));
    }

    private decimal? Median(string number, DateOnly date, string old, string filer)
    {
        if (number == null)
            return null;
        var late = _prices[(old, date)].Select(f => f.Cik).ToHashSet();
        var prices = _prices[(number, date)]
            .Where(f => !f.Withheld && f.Cik != filer && !late.Contains(f.Cik))
            .Select(f => f.Price).OfType<decimal>().ToList();
        return prices.Count >= 3 ? LateCusipRule.Median(prices) : null;
    }
}
