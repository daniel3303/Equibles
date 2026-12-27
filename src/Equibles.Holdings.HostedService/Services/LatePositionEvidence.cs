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
    private ILookup<Guid, LateWatch> _watches;
    private ILookup<Guid, StockSplit> _splits;
    private ILookup<(string, DateOnly), Observation> _prices;
    private ILookup<(string, string), Observation> _history;
    private ILookup<(Guid, string, string), LateCusipPosition> _prior;

    private sealed record Observation(
        string Cusip,
        string Cik,
        DateOnly Report,
        DateOnly Filed,
        string Accession,
        long Shares,
        long? Value,
        bool Withheld
    )
    {
        public decimal? Price =>
            Shares > 0
                ? new LateCusipHolding(
                    Shares,
                    Value ?? 0,
                    Filed >= FiledValueScale.WholeDollarEffectiveDate
                ).Price
                : null;
    }

    internal static async Task<LatePositionEvidence> Load(
        EquiblesFinancialDbContext db,
        IReadOnlyCollection<LateWatch> watches,
        DateOnly report,
        IReadOnlyCollection<string> ciks,
        bool applied,
        CancellationToken token
    )
    {
        var ids = watches.Select(w => w.Series?.Id).OfType<Guid>().ToList();
        var issuers = watches.Select(w => w.IssuerId).Distinct().ToList();
        var previous = UnrecordedCusipRule.QuarterEndBefore(report);
        var old = watches.Select(w => w.Cusip).ToList();
        var numbers = watches
            .SelectMany(w => new[] { w.Live(report), w.Live(previous), w.Cusip })
            .OfType<string>()
            .Distinct()
            .ToList();
        var quarters = await db.Set<LateCusipQuarter>()
            .AsNoTracking()
            .Where(q => ids.Contains(q.SeriesId) && q.ReportDate <= report)
            .ToListAsync(token);
        var splits = await StockSplitQueries
            .EffectiveForIssuers(db, issuers, report)
            .AsNoTracking()
            .ToListAsync(token);
        var canonical = ciks.Select(cik => CikNormalizer.Canonicalize(cik) ?? cik)
            .Distinct()
            .ToList();
        var archive = await db.Set<CusipArchiveFiling>()
            .AsNoTracking()
            .Where(f =>
                !f.IsRestated
                && numbers.Contains(f.Cusip)
                && (
                    f.ReportDate == report
                    || f.ReportDate == previous
                    || (
                        old.Contains(f.Cusip)
                        && f.ReportDate < report
                        && canonical.Contains(f.FilerCik.TrimStart('0'))
                    )
                )
            )
            .ToListAsync(token);
        var observations = await db.Set<LateCusipPosition>()
            .AsNoTracking()
            .Where(p =>
                p.SupersededBy == null
                && numbers.Contains(p.Cusip)
                && (
                    p.ReportDate == report
                    || p.ReportDate == previous
                    || (canonical.Contains(p.FilerCik.TrimStart('0')) && p.ReportDate < report)
                )
                && (!applied || p.IsApplied)
            )
            .Select(p => new LateCusipPosition
            {
                AccessionNumber = p.AccessionNumber,
                EquityIssuerId = p.EquityIssuerId,
                Cusip = p.Cusip,
                FilerCik = p.FilerCik,
                FilingDate = p.FilingDate,
                ReportDate = p.ReportDate,
                RawShares = p.RawShares,
                RawValue = p.RawValue,
                SourceComplete = p.SourceComplete,
                IsLate = p.IsLate,
                PublishedShares = p.PublishedShares,
                CarriesOffPrice = p.CarriesOffPrice,
            })
            .ToListAsync(token);

        // A filing can arrive both in realtime and in the archive. One filer contributes at
        // most one price. A partial filing can exclude its filer, but cannot supply a price.
        var readings = archive
            .Select(f => new Observation(
                f.Cusip,
                CikNormalizer.Canonicalize(f.FilerCik) ?? f.FilerCik,
                f.ReportDate,
                f.FilingDate,
                f.AccessionNumber,
                f.Shares ?? 0,
                f.PositionsRead ? f.FiledValue : null,
                false
            ))
            .Where(f => f.Shares > 0)
            .Concat(
                observations.Select(p => new Observation(
                    p.Cusip,
                    CikNormalizer.Canonicalize(p.FilerCik) ?? p.FilerCik,
                    p.ReportDate,
                    p.FilingDate,
                    p.AccessionNumber,
                    p.RawShares,
                    p.SourceComplete ? p.RawValue : null,
                    p.IsLate && p.PublishedShares == 0
                ))
            )
            .GroupBy(f => (f.Cusip, f.Report, f.Cik))
            .Select(g =>
                g.OrderBy(f => f.Filed).ThenBy(f => f.Accession, StringComparer.Ordinal).Last()
            )
            .ToList();
        return new LatePositionEvidence
        {
            _quarters = quarters.ToLookup(q => q.SeriesId),
            _watches = watches.ToLookup(w => w.IssuerId),
            _splits = splits.ToLookup(s => s.EquityIssuerId),
            _prices = readings.ToLookup(f => (f.Cusip, f.Report)),
            _history = readings.ToLookup(f => (f.Cusip, f.Cik)),
            _prior = observations
                .Where(p => p.IsLate)
                .ToLookup(p =>
                    (
                        p.EquityIssuerId,
                        p.Cusip,
                        CikNormalizer.Canonicalize(p.FilerCik) ?? p.FilerCik
                    )
                ),
        };
    }

    internal void Judge(LateCusipPosition row, LateWatch watch)
    {
        row.SeriesId = watch.Series?.Id;
        row.DecisionVersion = watch.Series?.DecisionVersion;
        row.EquitySecurityId = watch.SecurityId;
        row.LiveCusip = watch.Live(row.ReportDate);
        var cik = CikNormalizer.Canonicalize(row.FilerCik) ?? row.FilerCik;
        var prior = _prior[(watch.IssuerId, watch.Cusip, cik)]
            .Where(p => p.ReportDate < row.ReportDate)
            .OrderByDescending(p => p.ReportDate)
            .ThenByDescending(p => p.FilingDate)
            .ThenByDescending(p => p.AccessionNumber, StringComparer.Ordinal)
            .FirstOrDefault();
        var quarter = _quarters[watch.Series?.Id ?? Guid.Empty]
            .Where(q => q.ReportDate <= row.ReportDate && watch.Ready(q.ReportDate))
            .MaxBy(q => q.ReportDate);
        var live = Median(row.LiveCusip, row.ReportDate, watch.IssuerId, cik);
        if (
            quarter?.ReportDate == row.ReportDate
            && quarter.LiveCusip == row.LiveCusip
            && quarter.LivePriceFilers >= 3
            && row.LiveCusip != null
            && !_prices.Contains((row.LiveCusip, row.ReportDate))
        )
            live ??= quarter.LivePrice;

        var previous = UnrecordedCusipRule.QuarterEndBefore(row.ReportDate);
        var priorNumber = watch.Late(previous) ? watch.Live(previous) : watch.Cusip;
        var priorPrice = Median(priorNumber, previous, watch.IssuerId, cik);
        var events = LateCusipQuarterService.ReadSplitEvents(
            _splits[watch.IssuerId].ToList(),
            watch.ListingId
        );
        foreach (var split in events.Where(s => s.EffectiveDate > previous))
            priorPrice = split.Ratio is > 0 ? priorPrice / split.Ratio : null;
        var relevant = events
            .Where(s =>
                s.EffectiveDate > watch.Last || s.EffectiveDate > watch.Series?.QuarterBefore
            )
            .OrderBy(s => s.EffectiveDate)
            .ToList();
        var frozen =
            relevant.Count == 0
                ? null
                : _history[(watch.Cusip, cik)]
                    .Where(f => f.Report < relevant[0].EffectiveDate && !f.Withheld)
                    .MaxBy(f => f.Report)
                    ?.Shares;
        LatePositionRule.Judge(
            row,
            new LatePositionRule.Evidence(
                watch.Complete,
                quarter?.NearestIsHeld == true,
                watch.Ready(row.ReportDate),
                live,
                priorPrice,
                relevant,
                frozen,
                watch.ReceiptRatio,
                prior?.CarriesOffPrice == true
            )
        );
    }

    private decimal? Median(string number, DateOnly date, Guid issuer, string filer)
    {
        if (number == null)
            return null;
        // Several predecessors can lead to this exact live leg. None of their late filers
        // is an independent price, even when a different old number is being judged.
        var late = _watches[issuer]
            .Where(w => w.Late(date) && w.Cusip != number)
            .SelectMany(w => _prices[(w.Cusip, date)])
            .Select(f => f.Cik)
            .ToHashSet();
        var prices = _prices[(number, date)]
            .Where(f => !f.Withheld && f.Cik != filer && !late.Contains(f.Cik))
            .Select(f => f.Price)
            .OfType<decimal>()
            .ToList();
        return prices.Count >= 3 ? LateCusipRule.Median(prices) : null;
    }
}
