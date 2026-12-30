namespace Equibles.Prices.Data.Prices;

/// <summary>
/// A day no <see cref="PriceBar"/> combines sessions across: those before <paramref name="Date"/> on one side, that
/// day and those after it on the other.
/// </summary>
public readonly record struct PriceBarBreak(DateOnly Date, PriceBarBreakKind Kind)
{
    /// <summary>One break for each effective split day.</summary>
    public static IEnumerable<PriceBarBreak> Splits(IEnumerable<DateOnly> days) =>
        days.Select(day => new PriceBarBreak(day, PriceBarBreakKind.Split));

    /// <summary>One break for each first session on the new side of a confirmed price discrepancy.</summary>
    public static IEnumerable<PriceBarBreak> PriceDiscrepancies(
        IEnumerable<DateOnly> firstSessions
    ) => firstSessions.Select(day => new PriceBarBreak(day, PriceBarBreakKind.PriceDiscrepancy));
}
