using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Repositories.Models;

/// <summary>One listed-CUSIP claim a stored verdict gives, or may give, to another security.</summary>
public class WithdrawnCusipClaim
{
    public Guid EvidenceId { get; set; }

    public Guid EquityIssuerId { get; set; }

    public string IssuerName { get; set; }

    public string ListedTicker { get; set; }

    /// <summary>The CUSIP in upper case.</summary>
    public string Cusip { get; set; }

    public CusipWithdrawalProof Proof { get; set; }

    /// <summary>The first day the number settled under the symbol, when the other security's use of it began.</summary>
    public DateOnly? FirstSettledOn { get; set; }
}
