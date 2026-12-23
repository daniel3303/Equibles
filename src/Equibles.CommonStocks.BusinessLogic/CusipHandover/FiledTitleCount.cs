namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>How many distinct 13F filers gave one of the issuer's CUSIPs this title of class.</summary>
public sealed record FiledTitleCount(string Cusip, string Title, int Holders);
