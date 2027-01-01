namespace Equibles.Holdings.BusinessLogic;

/// <summary>How a market-wide 13F board shows one ranked security.</summary>
/// <param name="Ticker">The symbol it trades under today.</param>
/// <param name="Name">Null when nothing names the product itself; a surface then shows no name.</param>
public sealed record RankedSecurityLabel(string Ticker, string Name);
