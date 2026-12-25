using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// A company's cover pages in the order they were filed, up to the one in question. A company goes on counting the
/// same way when one of its reports lacks a figure the proof needs, so after a proven correction a cover page counts
/// again only once a filed figure shows that the cause is gone. Until then its count is unproven.
/// </summary>
internal sealed class CoverPageTrail
{
    /// <summary>
    /// The age of the oldest figure that a proof still in force needs. A proof holds until a filed figure shows that
    /// its cause is gone, which has taken nearly three years. In a shorter window the company's wrong cover page would
    /// count again on the day its last proof falls out.
    /// </summary>
    internal const int HistoryDays = 1_090;

    // Where a cover page lies between the last right count (0) and the count that was proven wrong (1) while it still
    // counts the wrong shares.
    private const decimal LowestPosition = 0.5m;
    private const decimal HighestPosition = 1.5m;

    // Nearer to the last right count than this, a cover page is as good as right.
    private const decimal RightCountTolerance = 0.03m;

    // How far the average or the balance sheet may lie from the cover page, in the shares that were wrong, to show that it
    // counts right.
    private const decimal AgreementTolerance = 0.25m;

    private readonly IReadOnlyList<CoverPage> _pages;

    private CoverPageTrail(IReadOnlyList<CoverPage> pages) => _pages = pages;

    /// <summary>Whether an earlier proof bears on the cover page, so that a split between the two matters.</summary>
    public bool ReachesBackToAProof =>
        _pages.Count > 0
        && _pages[^1].Correction == null
        && _pages.Any(page => page.Correction != null);

    /// <param name="count">The cover page in question, or the balance sheet that stands in for its count.</param>
    /// <param name="filed">Every 10-Q and 10-K of the company that may bear on it.</param>
    /// <param name="notCommon">The classes proven not to be common stock, which the count leaves out.</param>
    public static CoverPageTrail Of(
        OutsideOwnersShareCountReader.CoverCount count,
        IEnumerable<ReportShareFigures> filed,
        IReadOnlySet<string> notCommon
    )
    {
        // A batch loads what its oldest count needs. A newer one must not see more than its own window, or it would
        // depend on the counts it is asked with.
        var oldest = count.AsOf.AddDays(-HistoryDays);
        var window = filed
            .Where(report => !report.HasSheet || report.SheetDate >= oldest)
            .Select(report =>
                count.IsFromBalanceSheet && report.Report == count.Report
                    ? report.CountingItsSheet(count.AsOf, count.Shares)
                    : report
            )
            .ToList();
        var newest = window.FirstOrDefault(report => report.Report == count.Report);
        if (newest?.CoverDate != count.AsOf || Total(newest.Cover(notCommon)) != count.Shares)
            return new([]);
        var pages = new List<CoverPage>();
        foreach (
            var report in window
                .Where(report =>
                    report.CoverDate <= count.AsOf
                    && report.Report.FiledDate <= count.Report.FiledDate
                    && report != newest
                )
                .OrderBy(report => report.Report.FiledDate)
                .ThenBy(report => report.Report.Form.Value, StringComparer.Ordinal)
                .Append(newest)
        )
        {
            // An amendment that repeats an older cover page never was the company's newest count.
            if (pages.Count > 0 && report.CoverDate < pages[^1].AsOf)
                continue;
            var cover = report.Cover(notCommon);
            if (cover.Count > 0)
                pages.Add(new CoverPage(report, cover, window, notCommon));
        }
        return new(pages);
    }

    /// <param name="splits">The company's splits; none where <see cref="ReachesBackToAProof"/> is false.</param>
    /// <returns>Null where the cover page's own count stands.</returns>
    public ShareCountFinding Finding(IEnumerable<StockSplit> splits)
    {
        if (_pages.Count == 0)
            return null;
        var current = _pages[^1];
        if (current.Correction is { } correction)
            return ShareCountFinding.Of(correction);
        LastProof proof = null;
        var isUnproven = false;
        foreach (var page in _pages)
        {
            if (page.Correction is { } proven)
                proof = new(
                    proven.Reason,
                    page.AsOf,
                    page.AsOf,
                    proven.CoverShares,
                    proven.Shares,
                    proven.Reason == ShareCountCorrectionReason.ClassLeftOut
                        ? page.LeftOut.Classes
                        : []
                );
            else if (proof != null)
                (proof, isUnproven) = After(proof.OnTheBasisOf(page.AsOf, splits), page);
        }
        if (proof != null && isUnproven)
            return ShareCountFinding.Of(
                new UnprovenShareCount(
                    proof.Reason,
                    current.Count,
                    Math.Abs(proof.Moved),
                    proof.ProvenAsOf
                )
            );
        // Every figure shows that a class is missing, but not which of two about as large the cover page counts.
        return current.LeftOut is { MayBeTheCountedOne: true } leftOut
            ? ShareCountFinding.Of(
                new UnprovenShareCount(
                    ShareCountCorrectionReason.ClassLeftOut,
                    current.Count,
                    leftOut.Shares,
                    ProvenAsOf: null
                )
            )
            : null;
    }

    // What is left of the last proof after a cover page that proves nothing itself, and whether that page is unproven.
    private static (LastProof Proof, bool IsUnproven) After(LastProof proof, CoverPage page)
    {
        var report = page.Report;
        if (proof.LeftOut.Count > 0)
        {
            // This cover page names the classes again. The next one may leave them out as before, so the proof stands,
            // with the count and the size of the classes as they are now.
            if (proof.LeftOut.All(page.Cover.ContainsKey))
                return (
                    proof with
                    {
                        ProvenAsOf = page.AsOf,
                        BasisAsOf = page.AsOf,
                        CoverShares = page.Count - proof.LeftOut.Sum(line => page.Cover[line]),
                        Shares = page.Count,
                    },
                    false
                );
            // The report states that none is left, as after a conversion.
            if (
                proof.LeftOut.All(line =>
                    report.CoverCountsNoneOf(line) || SheetStatesNoneOf(report, line)
                )
            )
                return (null, false);
            // The report's own sheet says more about the cover page than an older count does. A 10-K's average of the year
            // can equal a cover page that leaves the class out.
            var sheet = report.OutstandingByCommonClass();
            if (sheet.Count > 1 && proof.LeftOut.All(sheet.ContainsKey))
                return (
                    proof,
                    page.Cover.Keys.Count(line => line != ReportShareFigures.AllClasses)
                        < sheet.Count
                        && page.Count < (1 - RightCountTolerance) * sheet.Values.Sum()
                );
        }
        if (
            SheetAgrees(proof, page)
            || report.BasicAverage() is { } average
                && Math.Abs(average - page.Count) <= AgreementTolerance * Math.Abs(proof.Moved)
        )
            return (null, false);
        var position = (page.Count - proof.Shares) / proof.Moved;
        return position < LowestPosition
            ? (null, false)
            : (
                proof,
                position <= HighestPosition
                    && Math.Abs(page.Count - proof.Shares) > RightCountTolerance * proof.Shares
            );
    }

    // Whether the balance sheet shows that its own number leaves the wrong shares out, and the cover page repeats it. One
    // that calls the issued shares outstanding shows nothing, and one may count the shares of an employee trust itself.
    private static bool SheetAgrees(LastProof proof, CoverPage page) =>
        proof.Reason switch
        {
            ShareCountCorrectionReason.OwnShares => HoldsNoOwnShares(page)
                || OutsideOwnersShareCount.NetSheet(page.Report, page.Cover) is { } net
                    && Math.Abs(page.Count - net.Outstanding) <= AgreementTolerance * net.Held,
            // That proof took the sheet for the right side already.
            ShareCountCorrectionReason.GroupHeldShares => OutsideOwnersShareCount.GapToSheet(
                page.Report,
                page.Cover
            )
                is { } gap
                && Math.Abs(gap) <= AgreementTolerance * Math.Abs(proof.Moved),
            _ => false,
        };

    private static bool SheetStatesNoneOf(ReportShareFigures report, string shareClass) =>
        report.IssuedShares(shareClass) == 0 || report.OutstandingShares(shareClass) == 0;

    private static bool HoldsNoOwnShares(CoverPage page)
    {
        var report = page.Report;
        return report.HeldByTheCompany() is { } held
            ? held == 0
            : page.Cover.Keys.All(line => report.HeldByTheCompany(line) == 0);
    }

    private static decimal Total(IReadOnlyDictionary<string, decimal> cover) => cover.Values.Sum();

    // The newest count known to be right, and what the cover page of that day counted instead.
    private sealed record LastProof(
        ShareCountCorrectionReason Reason,
        DateOnly ProvenAsOf,
        DateOnly BasisAsOf,
        decimal CoverShares,
        decimal Shares,
        IReadOnlyCollection<string> LeftOut
    )
    {
        // Below zero where the cover page left a class out.
        public decimal Moved => CoverShares - Shares;

        public LastProof OnTheBasisOf(DateOnly day, IEnumerable<StockSplit> splits)
        {
            var factor = SplitAdjustment.ShareCountFactor(
                BasisAsOf,
                splits.Where(split => split.EffectiveDate <= day)
            );
            return factor <= 0
                ? this with
                {
                    BasisAsOf = day,
                }
                : this with
                {
                    BasisAsOf = day,
                    CoverShares = CoverShares * factor,
                    Shares = Shares * factor,
                };
        }
    }

    // One report's cover page with what the report, and those filed before it, prove about it.
    private sealed class CoverPage
    {
        private readonly ShareReportHistory _history;

        public CoverPage(
            ReportShareFigures report,
            IReadOnlyDictionary<string, decimal> cover,
            IReadOnlyCollection<ReportShareFigures> filed,
            IReadOnlySet<string> notCommon
        )
        {
            Report = report;
            Cover = cover;
            Count = Total(cover);
            // Null for an amendment that repeats the cover page without a balance sheet: it proves nothing itself.
            _history = ShareReportHistory.Of(report.Report, filed, notCommon);
            Correction = _history == null ? null : OutsideOwnersShareCount.Of(_history, Count);
        }

        public ReportShareFigures Report { get; }

        public IReadOnlyDictionary<string, decimal> Cover { get; }

        public decimal Count { get; }

        public DateOnly AsOf => Report.CoverDate.Value;

        public ShareCountCorrection Correction { get; }

        public OutsideOwnersShareCount.LeftOutClasses LeftOut =>
            _history == null ? null : OutsideOwnersShareCount.ClassesLeftOut(_history, Count);
    }
}
