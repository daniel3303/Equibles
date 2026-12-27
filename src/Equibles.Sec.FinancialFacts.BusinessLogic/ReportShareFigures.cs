using System.Globalization;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// What one 10-Q or 10-K states about its company's shares: the cover page's count and, at the day of its balance
/// sheet, the issued, outstanding and own shares and the basic average, in total or by share class.
/// </summary>
internal sealed class ReportShareFigures
{
    /// <summary>The level of a figure stated for all classes together.</summary>
    internal const string AllClasses = "";

    private const string SharesUnit = "shares";
    internal const string CoverCount = "EntityCommonStockSharesOutstanding";
    internal const string Issued = "CommonStockSharesIssued";
    internal const string Outstanding = "CommonStockSharesOutstanding";

    internal static readonly string[] OwnShares =
    [
        "TreasuryStockCommonShares",
        "TreasuryStockShares",
        "TreasuryStockNumberOfSharesHeld",
    ];

    private const string TrustShares = "CommonStockSharesHeldInEmployeeTrustShares";

    // What the shares in an employee trust are carried at in the equity, a line of every balance sheet.
    private static readonly string[] TrustAmounts =
    [
        "CommonStockSharesHeldInEmployeeTrust",
        "CommonStockHeldInTrust",
        TrustShares,
    ];

    // The column of the equity statement where some quarterly reports state the issued shares instead of on the sheet.
    private const string EquityAxis = "us-gaap:StatementEquityComponentsAxis";

    // Where a report cuts its own shares, or the outstanding ones, by the group company that holds them.
    private const string LegalEntityAxis = "dei:LegalEntityAxis";
    private const string OwnerAxis = "srt:OwnershipAxis";

    private static readonly string[] BasicAverages =
    [
        "WeightedAverageNumberOfSharesOutstandingBasic",
        "WeightedAverageNumberOfShareOutstandingBasicAndDiluted",
    ];

    // Shorter spans are the stub periods of a merger or a new company.
    private const int ShortestAverageDays = 59;

    // How far apart two figures for one count may lie and still be the same one, once rounded.
    private const decimal RoundingTolerance = 0.005m;

    internal static readonly string[] Concepts =
    [
        CoverCount,
        Issued,
        Outstanding,
        .. OwnShares,
        .. BasicAverages,
        .. TrustAmounts,
        .. NonCommonShareClass.AuthorizedCounts,
    ];

    private readonly IReadOnlyCollection<ReportFigure> _figures;

    public ReportShareFigures(ShareReport report, IReadOnlyCollection<ReportFigure> figures)
    {
        Report = report;
        _figures = figures.Where(figure => figure.PeriodEnd <= report.FiledDate).ToList();
        SheetDate = Latest(BasicAverages) ?? Latest([Issued, Outstanding]) ?? DateOnly.MinValue;
        HasSheet = Stated([Issued, Outstanding]).Any(figure => figure.PeriodEnd == SheetDate);
        CoverDate = Latest([CoverCount], figure => figure.Value > 0 && ClassOf(figure) != null);
    }

    public ShareReport Report { get; }

    /// <summary>The end of the newest average, which is the day of the report's own balance sheet.</summary>
    public DateOnly SheetDate { get; }

    public bool HasSheet { get; }

    public DateOnly? CoverDate { get; }

    public bool IsAnnual => Report.Form == DocumentType.TenK || Report.Form == DocumentType.TenKa;

    /// <summary>
    /// The cover page's counts by class, or its one count for all, without <paramref name="notCommon"/>.
    /// </summary>
    public IReadOnlyDictionary<string, decimal> Cover(IReadOnlySet<string> notCommon)
    {
        var counts = Stated([CoverCount])
            .Where(figure =>
                figure.PeriodEnd == CoverDate && figure.Value > 0 && ClassOf(figure) != null
            )
            .GroupBy(ClassOf, StringComparer.Ordinal)
            .ToDictionary(level => level.Key, level => level.First().Value, StringComparer.Ordinal);
        return counts.TryGetValue(AllClasses, out var total)
            ? new Dictionary<string, decimal> { [AllClasses] = total }
            : counts
                .Where(count => !notCommon.Contains(count.Key))
                .ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// The same report as if its cover page stated <paramref name="count"/>, the outstanding shares of its balance sheet:
    /// class by class where they add up to it, those completed that the cover page alone counts.
    /// </summary>
    public ReportShareFigures CountingItsSheet(DateOnly asOf, decimal count)
    {
        var classes = Stated([Outstanding])
            .Where(figure => figure.PeriodEnd == SheetDate)
            .Concat(Stated([CoverCount]).Where(figure => figure.PeriodEnd == CoverDate))
            .Where(figure => figure.Value > 0 && ClassOf(figure) is not (null or AllClasses))
            .DistinctBy(ClassOf, StringComparer.Ordinal)
            .ToList();
        if (classes.Sum(figure => figure.Value) != count)
            classes = [new ReportFigure(CoverCount, count, []) { Unit = SharesUnit }];
        return new ReportShareFigures(
            Report,
            [
                .. _figures.Where(figure => figure.Tag != CoverCount),
                .. classes.Select(figure =>
                    figure with
                    {
                        Tag = CoverCount,
                        PeriodStart = asOf,
                        PeriodEnd = asOf,
                    }
                ),
            ]
        );
    }

    /// <summary>Whether the cover page names the class and counts none of it.</summary>
    public bool CoverCountsNoneOf(string shareClass) =>
        Stated([CoverCount])
            .Any(figure =>
                figure.PeriodEnd == CoverDate && figure.Value == 0 && ClassOf(figure) == shareClass
            );

    /// <summary>The outstanding shares of every class on the balance sheet that the report proves to be common stock.</summary>
    public IReadOnlyDictionary<string, decimal> OutstandingByCommonClass()
    {
        var classes = ByClass([Outstanding], OutstandingShares);
        // Beside two classes the plain member of common stock is their total.
        if (classes.Count > 2)
            classes.Remove(ShareClassTotal.CommonStockMember);
        return classes
            .Where(line => NonCommonShareClass.IsProvenCommon(line.Key, _figures))
            .ToDictionary(StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, decimal> BasicAverageByClass() =>
        ByClass(BasicAverages, BasicAverage);

    public decimal? IssuedShares(string shareClass = AllClasses) => OnSheet([Issued], shareClass);

    public decimal? OutstandingShares(string shareClass = AllClasses) =>
        OnSheet([Outstanding], shareClass);

    public decimal? HeldByTheCompany(string shareClass = AllClasses) =>
        OnSheet(OwnShares, shareClass);

    /// <summary>The blocks of the company's shares that its report states a company of the group to hold.</summary>
    public IReadOnlyCollection<decimal> GroupHeldBlocks =>
        Stated(OwnShares)
            .Where(figure => IsCutOnlyBy(figure, LegalEntityAxis))
            .Concat(Stated([Outstanding]).Where(figure => IsCutOnlyBy(figure, OwnerAxis)))
            .Where(figure => figure.PeriodEnd == SheetDate && figure.Value > 0)
            .Select(figure => figure.Value)
            .Distinct()
            .ToList();

    /// <summary>The issued shares of the balance sheet, or else of the common stock column of the equity statement.</summary>
    public decimal? IssuedCommonStock =>
        IssuedShares()
        ?? Only(
            Stated([Issued])
                .Where(figure =>
                    IsCutOnlyBy(figure, EquityAxis)
                    && figure.Names(ShareClassTotal.CommonStockMember)
                )
        );

    /// <summary>The shares the balance sheet states an employee trust to hold.</summary>
    public decimal? EmployeeTrustShares =>
        Only(Stated([TrustShares]).Where(figure => figure.Pairs.Count == 0 && figure.Value > 0));

    /// <summary>What those shares are carried at in the equity.</summary>
    public decimal? EmployeeTrustAmount =>
        _figures
            .Where(figure =>
                figure.Unit != SharesUnit
                && TrustAmounts.Contains(figure.Tag)
                && figure.Pairs.Count == 0
                && figure.PeriodEnd == SheetDate
            )
            .Max(figure => (decimal?)figure.Value);

    /// <summary>The basic average of the shortest period of about a quarter or more that ends on the sheet's day.</summary>
    public decimal? BasicAverage(string shareClass = AllClasses)
    {
        foreach (var tag in BasicAverages)
        {
            var newest = Stated([tag])
                .Where(figure =>
                    figure.PeriodEnd == SheetDate
                    && figure.Value > 0
                    && figure.PeriodEnd.DayNumber - figure.PeriodStart.DayNumber
                        >= ShortestAverageDays
                    && ClassOf(figure) == shareClass
                )
                .GroupBy(figure => figure.PeriodStart)
                .MaxBy(period => period.Key);
            if (newest != null)
                return MostExact(newest.Select(figure => figure.Value));
        }
        return null;
    }

    private Dictionary<string, decimal> ByClass(string[] tags, Func<string, decimal?> figureOf) =>
        Stated(tags)
            .Where(figure => figure.PeriodEnd == SheetDate)
            .Select(ClassOf)
            .Where(shareClass => shareClass is not (null or AllClasses))
            .Distinct(StringComparer.Ordinal)
            .Select(shareClass => (Class: shareClass, Shares: figureOf(shareClass)))
            .Where(line => line.Shares > 0)
            .ToDictionary(line => line.Class, line => line.Shares.Value, StringComparer.Ordinal);

    // The first of the concepts stated on the sheet's day, or null where it states two different figures.
    private decimal? OnSheet(string[] tags, string shareClass)
    {
        foreach (var tag in tags)
        {
            var values = Stated([tag])
                .Where(figure => figure.PeriodEnd == SheetDate && ClassOf(figure) == shareClass)
                .Select(figure => figure.Value)
                .Distinct()
                .ToList();
            if (values.Count == 0)
                continue;
            var largest = values.Max();
            return values.Count == 1 || values.Min() >= largest * (1 - RoundingTolerance)
                ? MostExact(values)
                : null;
        }
        return null;
    }

    // The one figure of the sheet's day, or null where there are several.
    private decimal? Only(IEnumerable<ReportFigure> figures) =>
        figures
            .Where(figure => figure.PeriodEnd == SheetDate)
            .Select(figure => figure.Value)
            .Distinct()
            .ToList()
            is [var only]
            ? only
            : null;

    private IEnumerable<ReportFigure> Stated(string[] tags) =>
        _figures.Where(figure => figure.Unit == SharesUnit && tags.Contains(figure.Tag));

    private DateOnly? Latest(string[] tags, Func<ReportFigure, bool> counts = null) =>
        Stated(tags)
            .Where(figure => counts?.Invoke(figure) != false)
            .Max(figure => (DateOnly?)figure.PeriodEnd);

    private static bool IsCutOnlyBy(ReportFigure figure, string axis) =>
        figure.Pairs is [var pair] && pair.Axis == axis;

    // All classes, the one class a figure is stated for, or null where it is cut any other way.
    private static string ClassOf(ReportFigure figure) =>
        figure.Pairs switch
        {
            [] => AllClasses,
            [var pair]
                when SharesOutstandingProvider.ClassOfStockAxes.Contains(pair.Axis)
                    && !ShareClassTotal.ExcludedMembers.Contains(pair.Member) => pair.Member,
            _ => null,
        };

    // The figure with the most digits before its trailing zeros: a note may repeat the sheet's count in thousands.
    private static decimal MostExact(IEnumerable<decimal> values) =>
        values
            .OrderByDescending(value =>
                value.ToString("F0", CultureInfo.InvariantCulture).TrimEnd('0').Length
            )
            .ThenByDescending(value => value)
            .First();
}
