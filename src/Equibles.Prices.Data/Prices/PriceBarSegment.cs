namespace Equibles.Prices.Data.Prices;

/// <summary>
/// Which part of a week or month a <see cref="PriceBar"/> covers when a <see cref="PriceBarBreak"/> divides its
/// traded sessions. The part runs from <paramref name="FirstSession"/> to the bar's own date, and names its place so
/// that a row cut off from its siblings by a page or a limit still reads as a part.
/// </summary>
/// <param name="FirstSession">The first traded session in the bar.</param>
/// <param name="Number">The part's place in its period, from 1 for the oldest.</param>
/// <param name="Count">How many traded parts the period has, whether or not the others are returned.</param>
/// <param name="PrecedingBreak">The latest break between this part and the one before; null on the oldest.</param>
/// <param name="FollowingBreak">The first break after this part; null on the newest.</param>
public sealed record PriceBarSegment(
    DateOnly FirstSession,
    int Number,
    int Count,
    PriceBarBreak? PrecedingBreak,
    PriceBarBreak? FollowingBreak
);
