using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

public static class LateCusipSeriesExtensions
{
    /// <summary>Stores a number's dates and chain; equal lists are left, so a followed row stays unchanged.</summary>
    public static void Describe(
        this LateCusipSeries series,
        LateCusipCandidate number,
        LateCusipChainStatus status
    )
    {
        series.LastSettledOn = number.LastSettledOn;
        series.QuarterBefore = number.QuarterBefore;
        series.QuarterAfter = number.QuarterAfter;
        series.ChainStatus = status;
        if (number.Chain.SequenceEqual(ChainedCusip.Read(series.ChainCusips, series.ChainStartsOn)))
            return;
        series.ChainCusips = [.. number.Chain.Select(next => next.Cusip)];
        series.ChainStartsOn = [.. number.Chain.Select(next => next.StartsOn)];
    }
}
