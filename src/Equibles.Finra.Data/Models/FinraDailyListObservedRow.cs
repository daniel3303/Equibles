namespace Equibles.Finra.Data.Models;

public sealed record FinraDailyListObservedRow(
    string SourceId,
    string PayloadDigest,
    DateOnly CalendarDay,
    string OldSymbol,
    string NewSymbol
);
