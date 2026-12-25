using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using CoverCount = Equibles.Sec.FinancialFacts.BusinessLogic.OutsideOwnersShareCountReader.CoverCount;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads the balance-sheet count of a 10-Q or 10-K for a later period than a company's latest usable cover-page count.
/// Such a report was read and states no count on its cover, or dates it outside its own filing window. Its sheet then
/// stands in, but only where the filings show that both count the same shares. An amendment never replaces a count: it
/// reports its own period again. <see cref="OutsideOwnersShareCountReader"/> judges the count as it judges a cover's.
/// </summary>
public sealed class NewerReportShareCountReader(
    FinancialFactRepository facts,
    FinancialConceptRepository concepts,
    StockSplitRepository stockSplits
)
{
    private const int IssuerBatchSize = 100;
    private const string SharesUnit = "shares";

    // How far apart a filing's balance-sheet count and its cover-page count may stand and still be read as one
    // measure, all common stock. The sheet is a few weeks older, so buybacks and grants part them slightly.
    private const decimal SameMeasureTolerance = 0.05m;

    // The same distance where the cover sums share classes and the sheet may leave one out. The smallest class a
    // 2026 sheet omits is 1.3% of its cover's shares, and BlackRock's exchangeable units, at 4.7%, pass the wider one.
    private const decimal ClassSumTolerance = 0.01m;

    // Own shares below this part of the count move it no more than grants and sales do.
    private const decimal SmallestOwnShares = 0.01m;

    // A count typed at another scale stands this far off without any filing having issued the shares.
    private const decimal OtherScaleFactor = 5m;

    /// <param name="questions">Cover-page counts, each the newest usable one filed by its day.</param>
    /// <param name="notCommon">The classes proven not to be common stock, as the cover-page counts leave them out.</param>
    /// <returns>The counts that replace one; a cover-page count that stays the newest is absent.</returns>
    public async Task<IReadOnlyDictionary<Question, SheetCount>> Read(
        IEnumerable<Question> questions,
        NonCommonShareClasses notCommon,
        CancellationToken cancellationToken = default
    )
    {
        var counts = new Dictionary<Question, SheetCount>();
        var keys = await concepts.Resolve(
            [FactTaxonomy.Dei, FactTaxonomy.UsGaap],
            [
                ReportShareFigures.CoverCount,
                ReportShareFigures.Outstanding,
                ReportShareFigures.Issued,
                .. ReportShareFigures.OwnShares,
            ],
            cancellationToken
        );
        List<Guid> Of(params string[] tags) =>
            keys.Where(key => tags.Contains(key.Tag)).Select(key => key.Id).ToList();
        var tags = new ShareConcepts(
            Of(ReportShareFigures.CoverCount),
            Of(ReportShareFigures.Outstanding),
            Of(ReportShareFigures.Issued),
            Of(ReportShareFigures.OwnShares)
        );
        if (tags.Sheet.Count == 0)
            return counts;
        var issuers = questions
            .Distinct()
            .GroupBy(question => question.Cover.Report.IssuerId)
            // As in OutsideOwnersShareCountReader: a statement reads back to its oldest count.
            .OrderBy(issuer => issuer.Min(question => question.Cover.AsOf))
            .ThenBy(issuer => issuer.Key);
        foreach (var batch in issuers.Chunk(IssuerBatchSize))
        {
            var asked = batch.SelectMany(issuer => issuer).ToList();
            var reports = await ReadLaterReports(asked, tags.Sheet, cancellationToken);
            var pairs = asked
                .Select(question => (Question: question, Filing: LaterReport(question, reports)))
                .Where(pair => pair.Filing != null)
                .ToList();
            if (pairs.Count == 0)
                continue;
            var filed = await ReadFilings(pairs, tags, cancellationToken);
            var splits = await new ShareCountSplitReader(stockSplits).Read(
                pairs.Select(pair => pair.Filing.Report.IssuerId).Distinct().ToList(),
                cancellationToken
            );
            foreach (var (question, report) in pairs)
            {
                var issuerId = question.Cover.Report.IssuerId;
                var count = Replacement(
                    question.Cover,
                    report,
                    filed.Where(fact => fact.EquityIssuerId == issuerId),
                    tags,
                    notCommon,
                    splits[issuerId].Where(split => split.EffectiveDate <= question.Day).ToList()
                );
                if (count != null)
                    counts.Add(question, count);
            }
        }
        return counts;
    }

    // A sheet dated after the count belongs to a report of a later period. A row dated after the report's own period is a
    // subsequent event. Whether the filing was read is picked from these few rows: as a filter it draws the planner to
    // the version index, and so through every filing read since the version changed.
    private async Task<ILookup<Guid, LaterFiling>> ReadLaterReports(
        List<Question> questions,
        List<Guid> sheetConceptIds,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = questions.Select(q => q.Cover.Report.IssuerId).Distinct().ToList();
        var oldest = questions.Min(q => q.Cover.AsOf);
        var firstFiled = questions.Min(q => q.Cover.Report.FiledDate);
        var lastDay = questions.Max(q => q.Day);
        var rows = await facts
            .GetByIssuerIds(issuerIds)
            .Where(fact =>
                sheetConceptIds.Contains(fact.FinancialConceptId)
                && fact.Unit == SharesUnit
                && fact.Value > 0
                && fact.PeriodEnd > oldest
                && fact.PeriodEnd <= fact.FiledDate
                && fact.FiledDate > firstFiled
                && fact.FiledDate <= lastDay
                && (fact.Form == DocumentType.TenQ || fact.Form == DocumentType.TenK)
                && fact.PeriodEnd <= fact.Document.ReportingForDate
            )
            .Select(fact => new
            {
                fact.EquityIssuerId,
                fact.AccessionNumber,
                fact.PeriodEnd,
                fact.FiledDate,
                fact.Form,
                IsRead = fact.Document.XbrlFactsVersion >= XbrlFilingRead.CoverCountVersion
                    && fact.Document.XbrlUncompressedSize
                        <= XbrlFilingRead.MaxParseableEnvelopeBytes,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        return rows.Where(row => row.IsRead)
            .Select(row => new LaterFiling(
                new ShareReport(row.EquityIssuerId, row.FiledDate, row.Form),
                row.AccessionNumber,
                row.PeriodEnd
            ))
            .ToLookup(report => report.Report.IssuerId);
    }

    private static LaterFiling LaterReport(Question question, ILookup<Guid, LaterFiling> reports) =>
        reports[question.Cover.Report.IssuerId]
            .Where(report =>
                report.SheetDate > question.Cover.AsOf
                && report.Report.FiledDate > question.Cover.Report.FiledDate
                && report.Report.FiledDate <= question.Day
            )
            .OrderByDescending(report => report.SheetDate)
            .ThenByDescending(report => report.Report.FiledDate)
            .ThenBy(report => report.AccessionNumber, StringComparer.Ordinal)
            .FirstOrDefault();

    // Every share count of the later reports and of the filings whose cover they may replace.
    private Task<FiledShareCounts> ReadFilings(
        List<(Question Question, LaterFiling Filing)> pairs,
        ShareConcepts tags,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = pairs.Select(pair => pair.Filing.Report.IssuerId).Distinct().ToList();
        var filedDates = pairs
            .SelectMany(pair =>
                new[] { pair.Filing.Report.FiledDate, pair.Question.Cover.Report.FiledDate }
            )
            .Distinct()
            .ToList();
        List<Guid> conceptIds = [.. tags.Cover, .. tags.Sheet, .. tags.Issued, .. tags.OwnShares];
        return FiledShareCounts.Read(
            facts,
            facts
                .GetByIssuerIds(issuerIds)
                .Where(fact =>
                    conceptIds.Contains(fact.FinancialConceptId)
                    && fact.Unit == SharesUnit
                    && filedDates.Contains(fact.FiledDate)
                ),
            cancellationToken
        );
    }

    private static SheetCount Replacement(
        CoverCount cover,
        LaterFiling report,
        FiledShareCounts filed,
        ShareConcepts tags,
        NonCommonShareClasses notCommon,
        IReadOnlyList<StockSplit> splits
    )
    {
        var own = filed.Where(fact => fact.AccessionNumber == report.AccessionNumber);
        var stated = own.Where(fact => tags.Cover.Contains(fact.FinancialConceptId));
        var left = notCommon.In(report.Report);
        // A cover page that counts only other securities by class states no count of the common stock.
        if (
            stated.Totals.Any(CurrentShareEvidenceDates.IsEligible)
            || stated.ByClass.Any(fact =>
                CurrentShareEvidenceDates.IsEligible(fact) && !left.Contains(stated.MemberOf(fact))
            )
        )
            return null;
        // A split between the sheet's day and the filing may or may not be in the sheet already.
        if (
            splits.Any(split =>
                split.EffectiveDate > report.SheetDate
                && split.EffectiveDate <= report.Report.FiledDate
            )
        )
            return null;
        var sheet = BalanceSheetShareCount.Of(
            own.Where(fact => tags.Sheet.Contains(fact.FinancialConceptId)),
            report.SheetDate
        );
        if (sheet == null)
            return null;

        var replaced = ReplacedCover.Of(cover, filed, tags, notCommon);
        if (CountsOwnSharesTheCoverLeftOut(sheet, own, replaced, tags, splits))
            return null;
        var completed = CompletedFromItsCover(sheet, stated, left);
        var total =
            completed ?? (CountsTheSameShares(replaced, sheet, splits) ? sheet.Total : null);
        if (total is not > 0 || total > long.MaxValue)
            return null;
        var (now, before) = (
            Restated(total.Value, report.SheetDate, splits),
            Restated(cover.Shares, cover.AsOf, splits)
        );
        return now > before * OtherScaleFactor || before > now * OtherScaleFactor
            ? null
            : new SheetCount(
                new CoverCount(report.Report, report.SheetDate, (long)total.Value)
                {
                    IsFromBalanceSheet = true,
                },
                report.AccessionNumber,
                SumsClasses: completed != null
                    || sheet.Classes.Count > 0
                    || replaced.Classes.Count > 0
            );
    }

    // Whether a newer sheet counts what the cover page it would replace counted: all common stock, without the
    // shares a cover adds or a sheet leaves out (treasury stock, a class, redeemable shares). The replaced count's
    // own filing answers it, by the same lines of its sheet; without a sheet there, only a near-equal count does, and
    // none does for a sum of classes.
    private static bool CountsTheSameShares(
        ReplacedCover replaced,
        BalanceSheetShareCount sheet,
        IReadOnlyList<StockSplit> splits
    )
    {
        var (cover, earlier) = (replaced.Count, replaced.Sheet);
        var restatedCover = Restated(cover.Shares, cover.AsOf, splits);
        var restatedSheet = Restated(sheet.Total, sheet.AsOf, splits);
        if (earlier == null)
            return replaced.Classes.Count == 0 && SameMeasure(restatedSheet, restatedCover);
        if (!earlier.Members.SetEquals(sheet.Members))
            return false;
        if (replaced.Classes.Count > 0)
            return SameMeasure(
                earlier.Total,
                cover.Shares,
                // Stating the very classes the cover sums, a sheet leaves none out.
                sheet.Members.SetEquals(replaced.Classes)
                    ? SameMeasureTolerance
                    : ClassSumTolerance
            );
        // Shares issued between the earlier sheet and its cover page are in the newer sheet too.
        return SameMeasure(earlier.Total, cover.Shares)
            || (earlier.Total < cover.Shares && restatedSheet >= restatedCover);
    }

    // Whether the sheet calls its issued shares outstanding after a cover page that left the company's own ones out. Where
    // the company retired them the two are rightly one number, and the issued shares fell by as many.
    private static bool CountsOwnSharesTheCoverLeftOut(
        BalanceSheetShareCount sheet,
        FiledShareCounts filing,
        ReplacedCover replaced,
        ShareConcepts tags,
        IReadOnlyList<StockSplit> splits
    )
    {
        decimal? Stated(FiledShareCounts of, List<Guid> concept, DateOnly day) =>
            of
                .Totals.FirstOrDefault(fact =>
                    concept.Contains(fact.FinancialConceptId) && fact.PeriodEnd == day
                )
                ?.Value;

        var cover = replaced.Count;
        var before = replaced
            .Filing.Totals.Where(fact =>
                tags.OwnShares.Contains(fact.FinancialConceptId) && fact.PeriodEnd <= cover.AsOf
            )
            .MaxBy(fact => fact.PeriodEnd);
        if (
            before == null
            || before.Value < SmallestOwnShares * cover.Shares
            || Stated(replaced.Filing, tags.Issued, before.PeriodEnd) is not { } issuedBefore
            || Stated(filing, tags.Issued, sheet.AsOf) is not { } issued
        )
            return false;
        var held = Restated(before.Value, before.PeriodEnd, splits);
        return Math.Abs(cover.Shares - (issuedBefore - before.Value)) <= 0.1m * before.Value
            && Math.Abs(sheet.Total - issued) <= 0.01m * held
            && Restated(issued, sheet.AsOf, splits)
                > Restated(issuedBefore, before.PeriodEnd, splits) - 0.5m * held;
    }

    private static bool SameMeasure(
        decimal count,
        decimal reference,
        decimal tolerance = SameMeasureTolerance
    ) => Math.Abs(count - reference) <= reference * tolerance;

    private static decimal Restated(decimal shares, DateOnly asOf, IReadOnlyList<StockSplit> splits)
    {
        var factor = SplitAdjustment.ShareCountFactor(asOf, splits);
        return factor <= 0 ? shares : SplitAdjustment.AdjustShareCount((long)shares, factor);
    }

    // The sheet's classes with those only the same report's cover page counts, or null when the cover contradicts a
    // class the sheet states. A sheet can tag one class and leave another to a cover whose own day is impossible.
    private static decimal? CompletedFromItsCover(
        BalanceSheetShareCount sheet,
        FiledShareCounts cover,
        IReadOnlySet<string> notCommon
    )
    {
        var latest = cover.Latest(
            cover.ByClass.Where(fact => !notCommon.Contains(cover.MemberOf(fact)))
        );
        if (sheet.Classes.Count == 0 || latest == null)
            return null;
        var axisFacts = cover
            .ByClass.Where(fact => cover.AxisOf(fact) == cover.AxisOf(latest))
            .Select(fact => (Member: cover.MemberOf(fact), fact.PeriodEnd, fact.Value))
            .ToList();
        if (
            !ShareClassTotal.StatesEveryClassAt(
                axisFacts
                    .Where(fact => !notCommon.Contains(fact.Member))
                    .Select(fact => (fact.Member, fact.PeriodEnd)),
                latest.PeriodEnd
            )
        )
            return null;
        var classes = ShareClassTotal.Classes(
            axisFacts
                .Where(fact => fact.PeriodEnd == latest.PeriodEnd)
                .Select(fact => (fact.Member, fact.Value)),
            notCommon
        );
        if (
            !sheet.Classes.All(line =>
                classes.Any(count =>
                    count.Member == line.Member && SameMeasure(line.Value, count.Value)
                )
            )
        )
            return null;
        var onSheet = sheet.Members;
        var total = sheet.Total + classes.Where(c => !onSheet.Contains(c.Member)).Sum(c => c.Value);
        // Every line stands this close to the cover's own, so a total that does not counted something twice.
        return SameMeasure(total, classes.Sum(c => c.Value)) ? total : null;
    }

    /// <param name="Cover">The newest usable cover-page count, as the cover page states it.</param>
    /// <param name="Day">The day asked about: only reports filed by it replace the count.</param>
    public sealed record Question(CoverCount Cover, DateOnly Day);

    /// <param name="Count">The count, on the split basis of its day, for <see cref="OutsideOwnersShareCountReader"/>.</param>
    /// <param name="SumsClasses">Whether the company has more than one class of common stock in the count.</param>
    public sealed record SheetCount(CoverCount Count, string AccessionNumber, bool SumsClasses);

    private sealed record ShareConcepts(
        List<Guid> Cover,
        List<Guid> Sheet,
        List<Guid> Issued,
        List<Guid> OwnShares
    );

    private sealed record LaterFiling(
        ShareReport Report,
        string AccessionNumber,
        DateOnly SheetDate
    );

    // The count a later sheet may replace, with the classes it sums (none where the cover page states a total), the
    // balance-sheet count of the same filing and every share count in it.
    private sealed record ReplacedCover(
        CoverCount Count,
        IReadOnlyCollection<string> Classes,
        BalanceSheetShareCount Sheet,
        FiledShareCounts Filing
    )
    {
        public static ReplacedCover Of(
            CoverCount count,
            FiledShareCounts filed,
            ShareConcepts tags,
            NonCommonShareClasses notCommon
        )
        {
            var covers = filed.Where(fact =>
                tags.Cover.Contains(fact.FinancialConceptId)
                && fact.PeriodEnd == count.AsOf
                && fact.FiledDate == count.Report.FiledDate
                && fact.Form == count.Report.Form
            );
            var total = covers.Totals.FirstOrDefault(fact => fact.Value == count.Shares);
            var latest = covers.Latest(covers.ByClass);
            var accession = (total ?? latest)?.AccessionNumber;
            var classes =
                total != null || latest == null
                    ? []
                    : ShareClassTotal.Classes(
                        covers
                            .ByClass.Where(fact =>
                                fact.AccessionNumber == accession
                                && covers.AxisOf(fact) == covers.AxisOf(latest)
                            )
                            .Select(fact => (covers.MemberOf(fact), fact.Value)),
                        notCommon.In(count.Report)
                    );
            var filing = filed.Where(fact => fact.AccessionNumber == accession);
            return new ReplacedCover(
                count,
                classes.Select(line => line.Member).ToList(),
                BalanceSheetShareCount.Of(
                    filing.Where(fact => tags.Sheet.Contains(fact.FinancialConceptId))
                ),
                filing
            );
        }
    }
}
