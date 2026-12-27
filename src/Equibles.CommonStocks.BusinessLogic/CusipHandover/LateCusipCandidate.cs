namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A replaced number, with the dates and the numbers after it that <see cref="LateCusipRule"/> needs.</summary>
/// <param name="Chain">The numbers after it, in the order they start.</param>
public sealed record LateCusipCandidate(
    string Cusip,
    DateOnly LastSettledOn,
    DateOnly QuarterBefore,
    DateOnly QuarterAfter,
    IReadOnlyList<ChainedCusip> Chain
)
{
    /// <summary>A number whose quarter-ends follow from its chain, as <see cref="UnrecordedCusipRule"/> sets them.</summary>
    public static LateCusipCandidate After(
        string cusip,
        DateOnly lastSettledOn,
        IReadOnlyList<ChainedCusip> chain
    )
    {
        var before = UnrecordedCusipRule.QuarterEndBefore(
            chain.Count > 0 ? chain[0].StartsOn : lastSettledOn.AddDays(1)
        );
        return new(
            cusip,
            lastSettledOn,
            before,
            UnrecordedCusipRule.QuarterEndAfter(before),
            chain
        );
    }

    /// <summary>The first quarter-end after a day.</summary>
    public static DateOnly FirstQuarterAfter(DateOnly day) =>
        UnrecordedCusipRule.QuarterEndAfter(UnrecordedCusipRule.QuarterEndBefore(day.AddDays(1)));

    /// <summary>The first elapsed quarter-end when no quarter can be judged yet.</summary>
    public static DateOnly? FirstElapsed(DateOnly? lastSettledOn, DateTime now)
    {
        if (lastSettledOn is not { } last)
            return null;
        var first = FirstQuarterAfter(last);
        return first < DateOnly.FromDateTime(now) ? first : null;
    }
}
