using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

public static class LateCusipSeriesExtensions
{
    /// <summary>Stores a number's dates and chain; equal lists are left, so a followed row stays unchanged.</summary>
    public static void Describe(
        this LateCusipSeries series,
        LateCusipCandidate number,
        ConvertedCusipChain conversion
    )
    {
        series.LastSettledOn = number?.LastSettledOn;
        series.QuarterBefore = number?.QuarterBefore;
        series.QuarterAfter = number?.QuarterAfter;
        series.ChainStatus = conversion?.Status ?? LateCusipChainStatus.Complete;
        var chain = conversion?.Numbers ?? number.Chain;
        if (chain.SequenceEqual(ChainedCusip.Read(series.ChainCusips, series.ChainStartsOn)))
            return;
        series.ChainCusips = [.. chain.Select(next => next.Cusip)];
        series.ChainStartsOn = [.. chain.Select(next => next.StartsOn)];
    }
}
