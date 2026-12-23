namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

public enum NordicNoticeStep
{
    Arrival,

    // The line trades on under another ISIN, or under another symbol.
    IsinChange,
    SymbolChange,
    Departure,
}
