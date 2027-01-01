namespace Equibles.DelayedTrades.BusinessLogic.Bars;

// What one settled file of a session says about a provisional bar.
public enum ProvisionalBarVerdict
{
    // The file prices the bar's own listing, and the settle wrote or confirmed the bar.
    Priced,

    // The venue's own file, read completely, states no price for the bar's line.
    Absent,

    // Anything else: the file neither prices the bar nor proves that it did not trade.
    Unproven,
}
