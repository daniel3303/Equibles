namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>A recorded split: how many shares one share became.</summary>
/// <param name="InPrices">
/// The stored closes of the issuer's listing were adjusted for it. An announced split, one the prices wait for and one of
/// another listing are not.
/// </param>
public sealed record ShareCountSplit(DateOnly Effective, decimal Ratio, bool InPrices = false);
