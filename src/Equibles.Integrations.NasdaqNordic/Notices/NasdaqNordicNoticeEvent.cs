namespace Equibles.Integrations.NasdaqNordic.Notices;

public enum NasdaqNordicNoticeKind
{
    // The notice is not one of the recorded statements, or lacks a fact one of them needs. It never moves a line.
    Unrecognised = 0,
    Move = 1,
    Admission = 2,
    Removal = 3,
}

// What a notice states about one share line of one exchange, every fact in the notice's own words.
public sealed class NasdaqNordicNoticeEvent
{
    public NasdaqNordicNoticeKind Kind { get; init; }

    // Why the notice was not recognised; null otherwise.
    public string Reason { get; init; }

    // Every valid ISIN the notice names, so a notice that was not recognised still shows which shares it speaks of.
    public IReadOnlyList<string> StatedIsins { get; init; } = [];
    public NasdaqNordicMarket Market { get; init; }
    public string Isin { get; init; }
    public string Symbol { get; init; }
    public string OrderBookId { get; init; }
    public string MarketIdentifierCode { get; init; }
    public string TradingCurrency { get; init; }

    // The board the share leaves and its last trading day there; null for an admission.
    public NasdaqNordicCategory? FromBoard { get; init; }
    public DateOnly? LastTradingDay { get; init; }

    // The board the share joins and its first trading day there; null for a removal.
    public NasdaqNordicCategory? ToBoard { get; init; }
    public DateOnly? FirstTradingDay { get; init; }

    // The wording leaves the event open ("provided that", "expected"), so only the register can prove it happened.
    public bool Conditional { get; init; }
}
