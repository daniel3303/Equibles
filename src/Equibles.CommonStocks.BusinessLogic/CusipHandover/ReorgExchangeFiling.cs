using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What one filing states about an exchange of shares, and the registrant whose shares they were.</summary>
public sealed record ReorgExchangeFiling(string PredecessorCik, ReorgExchangeStatus Status);
