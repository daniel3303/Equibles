namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>A recorded split: how many shares one share became.</summary>
public sealed record ShareCountSplit(DateOnly Effective, decimal Ratio);
