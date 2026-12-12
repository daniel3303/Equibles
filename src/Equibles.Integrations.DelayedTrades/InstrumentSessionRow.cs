namespace Equibles.Integrations.DelayedTrades;

// One session of an instrument's history as the venue keeps it: the same figures its session table states that day.
public sealed record InstrumentSessionRow(DateOnly SessionDate, SessionResultRow Result);
