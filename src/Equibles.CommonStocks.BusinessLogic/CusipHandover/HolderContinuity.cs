namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Whether the institutions that reported one number went on to report another, from their original
/// 13F filings. It proves nothing by itself: the holders of a share continue through a spin-off or a
/// merger as well.
/// </summary>
public sealed record HolderContinuity
{
    /// <summary>Raise it with any change that can give another figure.</summary>
    public const int Version = 1;

    private const int TogetherFilers = 5;
    private const int TogetherQuarters = 2;
    private const int LateFrom = 3;
    private const int LateUseFilers = 5;

    // Of the other number's filers at the same quarter-end, and of the old number's before the change.
    private const int NotablePercent = 5;

    // A 13F report is due this long after its quarter-end.
    private const int DaysToReport = 45;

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

    /// <summary>The most filers of the old number at any one quarter-end from the third after the change on.</summary>
    public int LateFilers { get; init; }

    /// <summary>How many of those quarter-ends have at least five.</summary>
    public int LateQuarters { get; init; }

    /// <summary>The old number stays in use long after the change by more than a few stragglers.</summary>
    public bool IsUsedLate =>
        LateFilers >= LateUseFilers && 100L * LateFilers >= (long)NotablePercent * Nominal.Before;

    /// <summary>The quarter-ends of the window at which both numbers are held by more than a few.</summary>
    public int QuartersTogether { get; init; }

    public bool AreHeldTogether => QuartersTogether > TogetherQuarters;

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
        var late = old.Where(entry =>
                entry.Key >= quarterAfter.AddDays(1).AddMonths(3 * LateFrom).AddDays(-1)
            )
            .Select(entry => entry.Value.Count)
            .ToList();
        return new HolderContinuity
        {
            Nominal = HolderContinuityFigures.Compare(
                At(old, quarterBefore),
                At(other, quarterAfter)
            ),
            MovedOn = before < quarters.Count ? quarters[before] : null,
            Moved =
                before > 0 && before < quarters.Count
                    ? HolderContinuityFigures.Compare(
                        At(old, quarters[before - 1]),
                        At(other, quarters[before])
                    )
                    : null,
            LateFilers = late.DefaultIfEmpty().Max(),
            LateQuarters = late.Count(filers => filers >= LateUseFilers),
            QuartersTogether = quarters.Count(quarter =>
                FilersAt(old, quarter) >= TogetherFilers
                && FilersAt(other, quarter) >= TogetherFilers
                && 100L * FilersAt(old, quarter) >= (long)NotablePercent * FilersAt(other, quarter)
            ),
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
