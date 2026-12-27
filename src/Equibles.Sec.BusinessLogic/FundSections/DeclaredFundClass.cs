namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>One share class of a declared fund; the ticker is empty when the header gives none.</summary>
public sealed record DeclaredFundClass(string ClassId, string Name, string Ticker);
