namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Whether the institutions that reported one number went on to report another, from their original
/// 13F filings. It proves nothing by itself: the holders of a share continue through a spin-off or a
/// merger as well.
/// </summary>
public sealed record HolderContinuity
{
    /// <summary>Raise it with any change that can give another figure.</summary>
    public const int Version = 2;

    // A few filers name a number by mistake, or keep an old one for years.
    private const int InUseFilers = 5;

    // Beside the old number's filers at the same quarter-end, and beside the most it had.
    private const int NextInUseOneIn = 20;
    private const int OldInUseOneIn = 5;

    // The holders cannot move away from a number most of them had already left.
    private const int IntactOneIn = 2;

    private const int QuartersAtTheEnd = 2;
    private const int LateFrom = 3;

    /// <summary>A 13F report is due this long after its quarter-end.</summary>
    public const int DaysToReport = 45;

    /// <summary>The old number at the last quarter-end before the change, the other at the first after it.</summary>
    public required HolderContinuityFigures Nominal { get; init; }

    /// <summary>
    /// The first quarter-end of the window at which the other number has more filers; null when none is.
    /// </summary>
    public DateOnly? MovedOn { get; init; }

    /// <summary>
    /// The old number at the quarter-end before <see cref="MovedOn"/>, the other at it; null when the
    /// holders moved nowhere in the window or before it began.
    /// </summary>
    public HolderContinuityFigures Moved { get; init; }

    /// <summary>
    /// Whether the change is judged on <see cref="Moved"/>: the holders moved one quarter-end beside the
    /// nominal pair, away from a number that still had at least half its filers.
    /// </summary>
    public bool ReadsMoved { get; init; }

    /// <summary>The one pair the change is judged on, never the better of the two.</summary>
    public HolderContinuityFigures Read => ReadsMoved ? Moved : Nominal;

    /// <summary>The most filers of the old number at a quarter-end of the window up to the last before the change.</summary>
    public int MostFilersBefore { get; init; }

    /// <summary>
    /// The quarter-ends of the window before the old side of <see cref="Read"/> at which the other number
    /// already has five filers and one for every twenty of the old number's.
    /// </summary>
    public int QuartersInUseBefore { get; init; }

    /// <summary>The other number did not take the old one's place: both existed before the change.</summary>
    public bool AreHeldTogether => QuartersInUseBefore > 0;

    /// <summary>The most filers of the old number at the last two quarter-ends of the window.</summary>
    public int MostFilersAtEnd { get; init; }

    /// <summary>The old number did not end: it keeps one filer for every five it had, and at least five.</summary>
    public bool IsUsedLate =>
        MostFilersAtEnd >= InUseFilers && (long)OldInUseOneIn * MostFilersAtEnd >= MostFilersBefore;

    /// <summary>The most filers of the old number at any one quarter-end from the third after the change on.</summary>
    public int LateFilers { get; init; }

    /// <summary>How many of those quarter-ends have at least five. Neither count decides anything.</summary>
    public int LateQuarters { get; init; }

    /// <summary>The quarter-ends at which anyone reports the old number.</summary>
    public int OldQuarters { get; init; }

    /// <summary>
    /// Whether the archives read hold the reports of every quarter-end of the window. Before that a
    /// missing holder says nothing.
    /// </summary>
    /// <param name="readThrough">The last day of the newest archive read.</param>
    public static bool IsReported(IReadOnlyList<DateOnly> quarters, DateOnly? readThrough) =>
        readThrough >= quarters[^1].AddDays(DaysToReport);

    /// <summary>The figures of one pair of numbers.</summary>
    /// <param name="old">Quarter-end, filer and shares of the old number, at every quarter-end.</param>
    /// <param name="other">The same of the number it is compared with.</param>
    /// <param name="quarters">The window (<see cref="UnrecordedCusipRule.ComparedQuarters"/>).</param>
    public static HolderContinuity Compare(
        IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, long>> old,
        IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, long>> other,
        DateOnly quarterBefore,
        DateOnly quarterAfter,
        IReadOnlyList<DateOnly> quarters
    )
    {
        var before = quarters
            .TakeWhile(quarter => FilersAt(other, quarter) <= FilersAt(old, quarter))
            .Count();
        DateOnly QuartersAfter(int count) =>
            quarterAfter.AddDays(1).AddMonths(3 * count).AddDays(-1);
        DateOnly? movedOn = before < quarters.Count ? quarters[before] : null;
        var most = quarters
            .Where(quarter => quarter <= quarterBefore)
            .Max(quarter => FilersAt(old, quarter));
        var readsMoved =
            before > 0
            && (movedOn == quarterBefore || movedOn == QuartersAfter(1))
            && most > 0
            && (long)IntactOneIn * FilersAt(old, quarters[before - 1]) >= most;
        var oldSide = readsMoved ? quarters[before - 1] : quarterBefore;
        var late = old.Where(entry => entry.Key >= QuartersAfter(LateFrom))
            .Select(entry => entry.Value.Count)
            .ToList();
        return new HolderContinuity
        {
            Nominal = HolderContinuityFigures.Compare(
                At(old, quarterBefore),
                At(other, quarterAfter)
            ),
            MovedOn = movedOn,
            Moved =
                before > 0 && before < quarters.Count
                    ? HolderContinuityFigures.Compare(
                        At(old, quarters[before - 1]),
                        At(other, quarters[before])
                    )
                    : null,
            ReadsMoved = readsMoved,
            MostFilersBefore = most,
            QuartersInUseBefore = quarters
                .TakeWhile(quarter => quarter < oldSide)
                .Count(quarter =>
                    FilersAt(other, quarter) >= InUseFilers
                    && (long)NextInUseOneIn * FilersAt(other, quarter) >= FilersAt(old, quarter)
                ),
            MostFilersAtEnd = quarters
                .TakeLast(QuartersAtTheEnd)
                .Max(quarter => FilersAt(old, quarter)),
            LateFilers = late.DefaultIfEmpty().Max(),
            LateQuarters = late.Count(filers => filers >= InUseFilers),
            OldQuarters = old.Count(entry => entry.Value.Count > 0),
        };
    }

    private static int FilersAt(
        IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, long>> held,
        DateOnly quarter
    ) => At(held, quarter).Count;

    private static IReadOnlyDictionary<string, long> At(
        IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, long>> held,
        DateOnly quarter
    ) => held.GetValueOrDefault(quarter) ?? new Dictionary<string, long>();
}
