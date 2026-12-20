using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.IdentityEvidence;

/// <summary>One identity row as its source stated it; a field the source leaves out stays null.</summary>
public sealed record IdentityStatement(IdentityEvidenceStanding Standing)
{
    public string Cik { get; init; }
    public string Isin { get; init; }
    public string Cusip { get; init; }
    public string Symbol { get; init; }
    public string Venue { get; init; }
    public string Name { get; init; }
    public string StatedAssetClass { get; init; }
    public string StatedSecurityType { get; init; }
    public string StatedSecurityGroup { get; init; }
}
