using Equibles.CommonStocks.Data.Helpers;

namespace Equibles.Sec.HostedService.Services;

/// <summary>One symbol an issuer's 12(b) cover registered, its title, and the newest filing stating it.</summary>
/// <param name="Symbol">The symbol in <see cref="TickerNormalizer.NormalizeIdentity"/> form.</param>
public sealed record RegisteredSymbol(string Symbol, string Title, DateOnly FiledDate);
