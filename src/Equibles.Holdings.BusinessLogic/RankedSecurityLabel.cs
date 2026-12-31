namespace Equibles.Holdings.BusinessLogic;

/// <param name="Name">Null when nothing names the product itself; a surface then shows no name.</param>
public sealed record RankedSecurityLabel(string Ticker, string Name);
