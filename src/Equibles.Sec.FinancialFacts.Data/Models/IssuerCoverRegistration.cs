using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>One row of a filing's cover-page 12(b) registration table, as that filing states it.</summary>
[Index(nameof(IssuerCoverEvidenceId), nameof(RowNumber), IsUnique = true)]
public class IssuerCoverRegistration : IssuerCoverStatementRow
{
    public virtual IssuerCoverEvidence Evidence { get; set; }

    /// <summary>The <c>dei:Security12bTitle</c>, read in full where the filing splits it.</summary>
    [Required]
    [MaxLength(500)]
    public string Title { get; set; }

    /// <summary>
    /// The filed symbol in the form <see cref="IssuerSecurityRegistration.TradingSymbol"/> has; null when the row
    /// states none.
    /// </summary>
    [MaxLength(32)]
    public string TradingSymbol { get; set; }

    /// <summary>The <c>dei:TradingSymbol</c> as written, "N/A" and class separators included.</summary>
    [MaxLength(100)]
    public string FiledTradingSymbol { get; set; }

    /// <summary>The <c>dei:SecurityExchangeName</c> from the same context, when filed.</summary>
    [MaxLength(100)]
    public string ExchangeName { get; set; }
}
