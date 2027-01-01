using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>The quarter-ends after a number's last day, as they are stored.</summary>
/// <param name="StopsBefore">The first elapsed quarter-end that is not decided.</param>
public sealed record LateCusipSequence(
    LateCusipSequenceState State,
    int Quarters = 0,
    int Held = 0,
    DateOnly? StopsBefore = null
)
{
    /// <param name="series">Null when the number is not watched.</param>
    /// <param name="lastSettledOn">The last day the number is judged with.</param>
    /// <param name="quarters">The stored quarter-ends of the series.</param>
    public static LateCusipSequence Read(
        LateCusipSeries series,
        DateOnly lastSettledOn,
        IReadOnlyCollection<(bool IsHeld, int RuleVersion)> quarters
    )
    {
        if (series is not { IsActive: true })
            return new(LateCusipSequenceState.Missing);
        var held = quarters.Count(quarter => quarter.IsHeld);
        // A sequence that stops early is not clear: a hold can begin at the quarter-end it stops at.
        var isDecided =
            series.ChainStatus == LateCusipChainStatus.Complete
            && series.StopsBefore == null
            && series.LastSettledOn == lastSettledOn
            && quarters.All(quarter => quarter.RuleVersion == LateCusipRule.Version);
        return new(
            !isDecided ? LateCusipSequenceState.Undecided
                : held > 0 ? LateCusipSequenceState.Held
                : LateCusipSequenceState.Clean,
            quarters.Count,
            held,
            series.StopsBefore
        );
    }
}
