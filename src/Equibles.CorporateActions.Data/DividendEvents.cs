namespace Equibles.CorporateActions.Data;

/// <summary>
/// One cash payment as several captured rows: sources date one payment a day or two apart, and a
/// price feed rounds its amount.
/// </summary>
public static class DividendEvents
{
    // Rows of one listing this close with one amount are one payment dated twice; a weekly payer's
    // next payment sits a week on, and a daily payer's are told apart by their record dates.
    public const int SameEventWindowDays = 3;

    /// <summary>
    /// Whether two amounts are one payment: a price feed keeps three decimals of a per-share amount
    /// and a restated one a few more, while a larger gap is another payment or a spin-off adjustment.
    /// </summary>
    public static bool IsSameAmount(decimal stated, decimal held)
    {
        var gap = Math.Abs(stated - held);
        return gap <= 0.0005m || gap <= 0.005m && gap <= held * 0.02m;
    }
}
