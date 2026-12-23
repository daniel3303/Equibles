namespace Equibles.Integrations.NasdaqNordic.Notices;

public enum NasdaqNordicNoticeKind
{
    // The notice is not one of the recorded statements, or lacks a fact one of them needs. It never moves a line.
    Unrecognised = 0,
    Move = 1,
    Admission = 2,
    Removal = 3,

    // The share's line keeps its board and takes another symbol.
    SymbolChange = 4,

    // The share trades on under another ISIN, at times with another symbol as well.
    IsinChange = 5,

    // The notice is a recorded one and leaves every line of these boards as it is: observation status, a suspension, an
    // adviser, a classification, a segment, a share count, an issuer's name, or the secondary quotations of the First
    // North Trading List.
    Unrelated = 6,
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

    // The share's ISIN and symbol from the event on. A change of ISIN can leave the symbol unstated.
    public string Isin { get; init; }
    public string Symbol { get; init; }

    // What a change replaces; null where the event changes neither.
    public string FormerIsin { get; init; }
    public string FormerSymbol { get; init; }
    public string OrderBookId { get; init; }
    public string MarketIdentifierCode { get; init; }
    public string TradingCurrency { get; init; }

    // The currency the share's segment is named after ("Mid Cap Stockholm SEK"), where no trading currency is stated.
    public string SegmentCurrency { get; init; }

    // The board the share leaves and its last trading day there. The day is null when the notice of the admission names the
    // board and leaves its last day to the notice of the removal; both are null for an admission from outside.
    public NasdaqNordicCategory? FromBoard { get; init; }
    public DateOnly? LastTradingDay { get; init; }

    // The board the share joins, or changes on, and the first trading day that holds; null for a removal.
    public NasdaqNordicCategory? ToBoard { get; init; }
    public DateOnly? FirstTradingDay { get; init; }

    // The wording leaves the event open ("provided that", "expected"), so only the register can prove it happened.
    public bool Conditional { get; init; }
}
