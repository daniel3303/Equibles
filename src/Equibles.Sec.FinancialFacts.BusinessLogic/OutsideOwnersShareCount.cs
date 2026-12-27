namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The common stock held by a company's outside owners, where the report behind a cover page proves that its count
/// is another one. The proof is always an identity between figures the company filed; its basic average, which never
/// counts such shares, only says on which side of the identity the outside owners stand and sets no number itself.
/// </summary>
internal static class OutsideOwnersShareCount
{
    private delegate ShareCountCorrection Proof(ShareReportHistory history, decimal count);

    private static readonly Proof[] Proofs =
    [
        CountsOwnShares,
        CountsGroupHeldShares,
        CountsEmployeeTrustShares,
        LeavesAClassOut,
    ];

    // Below this share of the count nothing is corrected: grants and sales between the sheet and the cover move as much.
    private const decimal SmallestShare = 0.01m;

    /// <param name="history">The report that states <paramref name="count"/>, with the earlier ones.</param>
    /// <param name="count">The common stock counted on the cover page.</param>
    /// <returns>Null where the count stands, or where it cannot be shown which count is right.</returns>
    public static ShareCountCorrection Of(ShareReportHistory history, decimal count)
    {
        if (count <= 0 || Total(history.CoverOf(history.Current)) != count)
            return null;
        var proven = Proofs.Select(proof => proof(history, count)).OfType<ShareCountCorrection>();
        // Two proofs at once explain one gap twice, so one of them misreads the report.
        return proven.Take(2).ToList() is [var only] ? only : null;
    }

    // ---- Own shares -------------------------------------------------------------------------------------------------

    // How far the cover page may lie from the issued shares, in own shares: grants after the sheet's day.
    private const decimal IssuedTolerance = 0.05m;
    private const decimal IssuedToleranceInTotal = 0.02m;

    // A cover page that repeats the issued shares never lies below them but by rounding.
    private const decimal BelowIssuedTolerance = 0.005m;

    private const decimal SheetTolerance = 0.01m;

    // How long a cover page that left the own shares out shows how the company counts.
    private const int NetCoverDays = 740;

    // A cover page that repeats the issued shares counts those the company bought back, when the average of the quarter
    // stands where the count without them does, in this report and in the one before.
    private static ShareCountCorrection CountsOwnShares(ShareReportHistory history, decimal count)
    {
        var current = history.Current;
        if (
            OwnSharesIn(current, history.CoverOf(current)) is not { SheetAgrees: true } own
            || own.Shares < SmallestShare * count
            || current.BasicAverage() is not { } average
        )
            return null;

        // Where the sheet calls the issued shares outstanding, only the average speaks against it. New shares pull the
        // average down as well, so a wide band needs a filed net count behind it.
        var (lowest, highest) = own.SheetCallsIssuedOutstanding
            ? (0.9m, 1.1m)
            : (0.6m, HasStatedNetCount(history, own) ? 1.75m : 1.25m);
        bool IsNet(decimal cover, decimal shares, decimal quarter) =>
            (cover - quarter) / shares is var position && position >= lowest && position <= highest;

        if (!IsNet(count, own.Shares, average) || history.Previous is not { } previous)
            return null;
        var previousCover = history.CoverOf(previous);
        var repeatsIssued =
            OwnSharesIn(previous, previousCover) is { SheetAgrees: true } before
            && previous.BasicAverage() is { } quarter
            && IsNet(Total(previousCover), before.Shares, quarter);
        // After a net cover page, a count at the issued shares is the other count, not as many shares sold.
        var turnedToIssued =
            !own.SheetCallsIssuedOutstanding
            && own.IsAtIssued
            && StatesNetCount(previous, previousCover);
        return repeatsIssued || turnedToIssued
            ? new ShareCountCorrection(
                ShareCountCorrectionReason.OwnShares,
                count,
                own.Shares,
                count - own.Shares,
                own.Issued,
                average
            )
            : null;
    }

    private static bool HasStatedNetCount(ShareReportHistory history, OwnSharesOnCover own) =>
        own.SheetStatesNetCount
        || history
            .Reports.Skip(1)
            .Any(report =>
                history.DaysSince(report) <= NetCoverDays
                && StatesNetCount(report, history.CoverOf(report))
            );

    // The own shares inside a cover page's count, over the classes whose count repeats the issued shares.
    private static OwnSharesOnCover OwnSharesIn(
        ReportShareFigures report,
        IReadOnlyDictionary<string, decimal> cover
    )
    {
        var lines = new List<OwnSharesLine>();
        foreach (var (shareClass, count) in cover)
        {
            // A cover page may name the only class where the sheet states it without one.
            var level =
                cover.Count == 1
                && report.IssuedShares(shareClass) == null
                && report.HeldByTheCompany(shareClass) == null
                    ? ReportShareFigures.AllClasses
                    : shareClass;
            if (
                report.IssuedShares(level) is { } issued
                && report.HeldByTheCompany(level) is { } held
                && held > 0
                && held < issued
                && Math.Abs(count - issued) <= IssuedTolerance * held
                && issued - count <= BelowIssuedTolerance * held
            )
                lines.Add(new(count, issued, held, report.OutstandingShares(level)));
        }
        if (lines.Count == 0)
            return null;
        var shares = lines.Sum(line => line.Held);
        var distance = Math.Abs(lines.Sum(line => line.Count - line.Issued)) / shares;
        return distance > IssuedToleranceInTotal
            ? null
            : new OwnSharesOnCover(
                shares,
                lines.Sum(line => line.Issued),
                SheetAgrees: lines.TrueForAll(line =>
                    line.Outstanding == null || line.OutstandingIsNet || line.OutstandingIsIssued
                ),
                SheetStatesNetCount: lines.TrueForAll(line => line.OutstandingIsNet),
                SheetCallsIssuedOutstanding: lines.Exists(line =>
                    line.OutstandingIsIssued && !line.OutstandingIsNet
                ),
                IsAtIssued: distance <= SheetTolerance
                    && lines.TrueForAll(line => line.CountReachesIssued)
            );
    }

    /// <summary>
    /// The outstanding shares of a balance sheet that proves them to be the issued shares without its own ones, and those
    /// own shares, over the classes of the cover page; null where it does not.
    /// </summary>
    internal static (decimal Outstanding, decimal Held)? NetSheet(
        ReportShareFigures report,
        IReadOnlyDictionary<string, decimal> cover
    )
    {
        var lines = cover
            .Keys.Select(shareClass =>
                report.IssuedShares(shareClass) == null ? ReportShareFigures.AllClasses : shareClass
            )
            .Distinct(StringComparer.Ordinal)
            .Select(level =>
                report.IssuedShares(level) is { } issued
                && report.HeldByTheCompany(level) is { } held
                    ? new OwnSharesLine(0, issued, held, report.OutstandingShares(level))
                    : null
            )
            .ToList();
        return
            lines.Count > 0
            && lines.TrueForAll(line => line is { Held: > 0, OutstandingIsNet: true })
            ? (lines.Sum(line => line.Outstanding.Value), lines.Sum(line => line.Held))
            : null;
    }

    private static bool StatesNetCount(
        ReportShareFigures report,
        IReadOnlyDictionary<string, decimal> cover
    )
    {
        decimal net = 0;
        decimal held = 0;
        foreach (var shareClass in cover.Keys)
        {
            var level =
                report.IssuedShares(shareClass) == null
                    ? ReportShareFigures.AllClasses
                    : shareClass;
            if (report.IssuedShares(level) is not > 0 || report.HeldByTheCompany(level) is not > 0)
                return false;
            net += report.IssuedShares(level).Value - report.HeldByTheCompany(level).Value;
            held += report.HeldByTheCompany(level).Value;
        }
        return held > 0 && Math.Abs(Total(cover) - net) <= 0.1m * held;
    }

    private sealed record OwnSharesLine(
        decimal Count,
        decimal Issued,
        decimal Held,
        decimal? Outstanding
    )
    {
        public bool OutstandingIsNet =>
            Outstanding is { } stated
            && Math.Abs(stated - (Issued - Held)) <= SheetTolerance * Held;

        public bool OutstandingIsIssued =>
            Outstanding is { } stated && Math.Abs(stated - Issued) <= SheetTolerance * Held;

        // A sheet in thousands may round the issued shares up past the cover page's exact count.
        public bool CountReachesIssued => Count >= Issued - (Issued % 1_000 == 0 ? 500 : 0);
    }

    private sealed record OwnSharesOnCover(
        decimal Shares,
        decimal Issued,
        bool SheetAgrees,
        bool SheetStatesNetCount,
        bool SheetCallsIssuedOutstanding,
        bool IsAtIssued
    );

    // ---- Shares held inside the group -------------------------------------------------------------------------------

    private const decimal SmallestBlock = 0.02m;

    // How far a block may lie from the gap it explains: grants and sales between the sheet and the cover.
    private const decimal LowestBlock = 0.9m;
    private const decimal HighestBlock = 1.1m;

    // A block stated in the last annual report still stands while the gap of every later report repeats it.
    private const decimal RepeatedBlockTolerance = 0.01m;

    private const decimal AverageTolerance = 0.25m;

    // A company of the group can hold shares of its parent. The cover page counts them and the balance sheet, which
    // consolidates that company, does not, so the block the report states is the gap between the two.
    // A subsidiary that files the same report as a co-registrant stores the same figures, and nothing here tells it
    // from the parent whose cover page this is: it must not get the parent's corrected count as its own.
    private static ShareCountCorrection CountsGroupHeldShares(
        ShareReportHistory history,
        decimal count
    )
    {
        var current = history.Current;
        if (
            history.NewestStating(report => report.GroupHeldBlocks.Count > 0) is not { } source
            || GapToSheet(current, history.CoverOf(current)) is not { } gap
            || current.BasicAverage() is not { } average
        )
            return null;
        bool Explains(decimal shares, decimal distance) =>
            distance != 0 && shares / distance is >= LowestBlock and <= HighestBlock;

        var blocks = source.GroupHeldBlocks.Where(shares => Explains(shares, gap)).ToList();
        if (
            blocks is not [var block]
            || block < SmallestBlock * count
            || Math.Abs(average - (count - block)) > AverageTolerance * block
        )
            return null;
        var isRepeated =
            source == current
                ? history.Previous is { } previous
                    && GapToSheet(previous, history.CoverOf(previous)) is { } before
                    && Explains(block, before)
                : history
                    .Since(source)
                    .Select(report => GapToSheet(report, history.CoverOf(report)))
                    .OfType<decimal>()
                    .All(known => Math.Abs(known - block) <= RepeatedBlockTolerance * block);
        return isRepeated
            ? new ShareCountCorrection(
                ShareCountCorrectionReason.GroupHeldShares,
                count,
                block,
                count - block,
                BasicAverage: average
            )
            : null;
    }

    // What the cover page of a report counts beyond its balance sheet, or null where either is not stated.
    internal static decimal? GapToSheet(
        ReportShareFigures report,
        IReadOnlyDictionary<string, decimal> cover
    )
    {
        if (cover.Count == 0)
            return null;
        var stated = report.OutstandingShares() ?? report.IssuedShares();
        if (stated == null)
        {
            var classes = cover.Keys.Select(report.OutstandingShares).ToList();
            stated = classes.Contains(null) ? null : classes.Sum();
        }
        return Total(cover) - stated;
    }

    // ---- Shares in an employee trust --------------------------------------------------------------------------------

    private const decimal TrustIssuedTolerance = 0.05m;

    // Where the average stands below the cover page, in shares of the trust, when it leaves all of them out.
    private const decimal LowestTrustPosition = 0.75m;
    private const decimal HighestTrustPosition = 1.25m;

    // A trust that is carried at the same amount has neither bought nor given out a share.
    private const decimal TrustAmountTolerance = 0.0005m;

    private const decimal AboveSheetTolerance = 0.02m;

    // Shares in an employee trust are left out when the company's own basic average leaves them out: it then says that
    // they are not outstanding yet. A trust whose shares the average counts holds them for employees who own them.
    private static ShareCountCorrection CountsEmployeeTrustShares(
        ShareReportHistory history,
        decimal count
    )
    {
        var current = history.Current;
        if (
            history.NewestStating(report => report.EmployeeTrustShares != null) is not { } source
            || source.EmployeeTrustShares is not { } trust
            || trust < SmallestShare * count
            || !StandsUnchangedSince(history, source)
            || current.IssuedCommonStock is not { } issued
            || Math.Abs(count - issued) > TrustIssuedTolerance * trust
            || current.BasicAverage() is not { } average
            || history.Previous is not { } previous
        )
            return null;
        bool AverageLeavesTheTrustOut(ReportShareFigures report) =>
            (Total(history.CoverOf(report)) - report.BasicAverage()) / trust
                is >= LowestTrustPosition
                    and <= HighestTrustPosition;

        if (!AverageLeavesTheTrustOut(current) || !AverageLeavesTheTrustOut(previous))
            return null;
        // A cover page above the sheet's outstanding shares may count other shares as well.
        return
            current.OutstandingShares() is { } outstanding
            && count > outstanding * (1 + AboveSheetTolerance)
            ? null
            : new ShareCountCorrection(
                ShareCountCorrectionReason.EmployeeTrust,
                count,
                trust,
                count - trust,
                issued,
                average
            );
    }

    private static bool StandsUnchangedSince(
        ShareReportHistory history,
        ReportShareFigures source
    ) =>
        source == history.Current
        || (
            source.EmployeeTrustAmount is { } stated
            && stated > 0
            && history
                .Since(source)
                .All(report =>
                    report.EmployeeTrustAmount is { } amount
                    && Math.Abs(amount - stated) <= TrustAmountTolerance * stated
                )
        );

    // ---- A class of common stock the cover page leaves out ----------------------------------------------------------

    // How far the counted classes may move between the sheet and the cover: of the count, and of what is left out.
    private const decimal CountedClassTolerance = 0.03m;
    private const decimal CountedClassToleranceInLeftOut = 0.25m;

    // A class nearer to the count than this could be the one the cover page counts.
    private const decimal OtherClassDistance = 0.25m;

    // Where the average stands above the cover page, in shares left out, when it counts all of them.
    private const decimal LowestLeftOutPosition = 0.75m;
    private const decimal HighestLeftOutPosition = 1.25m;
    private const decimal ClassAverageTolerance = 0.05m;

    // A cover page may name one class of a company that has more, or state its count as if it were the only one. The
    // sheet shows which class it is, and the average has to count the others as well before they are added.
    private static ShareCountCorrection LeavesAClassOut(
        ShareReportHistory history,
        decimal count
    ) =>
        ClassesLeftOut(history, count) is { MayBeTheCountedOne: false } leftOut
            ? new ShareCountCorrection(
                ShareCountCorrectionReason.ClassLeftOut,
                count,
                leftOut.Shares,
                count + leftOut.Shares,
                BasicAverage: leftOut.Average
            )
            : null;

    /// <summary>The classes of common stock that every figure of the report shows its cover page to leave out.</summary>
    /// <param name="MayBeTheCountedOne">
    /// Set where a cover page that names no class counts one of two about as large, so that either may be the missing one.
    /// </param>
    internal sealed record LeftOutClasses(
        IReadOnlyCollection<string> Classes,
        decimal Shares,
        decimal? Average,
        bool MayBeTheCountedOne
    );

    internal static LeftOutClasses ClassesLeftOut(ShareReportHistory history, decimal count)
    {
        var report = history.Current;
        var sheet = report.OutstandingByCommonClass();
        if (sheet.Count < 2)
            return null;
        var cover = history.CoverOf(report);
        // A single class the sheet does not know is the filer's name for its one count.
        var namesNoClass = cover.Count == 1 && !sheet.ContainsKey(cover.Keys.Single());
        var counted = namesNoClass
            ? new Dictionary<string, decimal>
            {
                [sheet.MinBy(line => Math.Abs(line.Value - count)).Key] = count,
            }
            : cover;
        var leftOut = sheet.Where(line => !counted.ContainsKey(line.Key)).ToList();
        if (
            leftOut.Count == 0
            || !counted.Keys.All(sheet.ContainsKey)
            || leftOut.Exists(line => report.CoverCountsNoneOf(line.Key))
        )
            return null;
        var shares = leftOut.Sum(line => line.Value);
        var moved = counted.Sum(line => Math.Abs(sheet[line.Key] - line.Value));
        if (
            shares < SmallestShare * count
            || moved > CountedClassTolerance * count
            || moved > CountedClassToleranceInLeftOut * shares
        )
            return null;
        var average = report.BasicAverage();
        var averageCountsAll = average is { } total
            ? (total - count) / shares is >= LowestLeftOutPosition and <= HighestLeftOutPosition
            : EveryClassHasItsAverage(sheet, report.BasicAverageByClass());
        return averageCountsAll
            ? new LeftOutClasses(
                leftOut.ConvertAll(line => line.Key),
                shares,
                average,
                MayBeTheCountedOne: namesNoClass
                    && leftOut.Exists(line =>
                        Math.Abs(line.Value - count) < OtherClassDistance * count
                    )
            )
            : null;
    }

    private static bool EveryClassHasItsAverage(
        IReadOnlyDictionary<string, decimal> sheet,
        IReadOnlyDictionary<string, decimal> averages
    ) =>
        averages.Count == sheet.Count
        && sheet.All(line =>
            averages.TryGetValue(line.Key, out var average)
            && Math.Abs(average - line.Value) <= ClassAverageTolerance * line.Value
        );

    private static decimal Total(IReadOnlyDictionary<string, decimal> cover) => cover.Values.Sum();
}
