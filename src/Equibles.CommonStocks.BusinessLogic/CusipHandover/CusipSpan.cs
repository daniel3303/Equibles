namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// The first and last settlement days on which the SEC fails archive pairs a CUSIP with a symbol,
/// spelled as <see cref="Data.Helpers.TickerNormalizer.ArchiveSymbol"/> spells it.
/// </summary>
public sealed record CusipSpan(string Cusip, string Symbol, DateOnly First, DateOnly Last);
