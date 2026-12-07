namespace Equibles.InsiderTrading.Repositories.Models;

/// <summary>An issuer and lead owner whose filings may report one trade more than once.</summary>
public class InsiderRepeatCandidate
{
    public Guid EquityIssuerId { get; set; }
    public Guid InsiderOwnerId { get; set; }
}
