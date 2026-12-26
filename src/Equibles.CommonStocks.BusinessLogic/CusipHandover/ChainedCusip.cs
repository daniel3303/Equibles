namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A number that follows another one, with the first day it settled.</summary>
public sealed record ChainedCusip(string Cusip, DateOnly StartsOn)
{
    /// <summary>The chain stored in two lists of one length; empty when it was not stored yet.</summary>
    public static IReadOnlyList<ChainedCusip> Read(
        IReadOnlyList<string> cusips,
        IReadOnlyList<DateOnly> startsOn
    ) =>
        cusips == null || startsOn == null
            ? []
            : cusips.Zip(startsOn, (cusip, day) => new ChainedCusip(cusip, day)).ToList();

    /// <summary>The number in use on a day: the last to start on or before it; null before the first.</summary>
    /// <param name="chain">The numbers in the order they start.</param>
    public static string AliveAt(IReadOnlyList<ChainedCusip> chain, DateOnly day) =>
        chain.LastOrDefault(number => number.StartsOn <= day)?.Cusip;
}
