using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// One <c>dei:EntityCommonStockSharesOutstanding</c> a filing's cover states, including a class it registers no
/// security of. A context that states several amounts keeps each of them, all marked in
/// <see cref="IssuerCoverStatementRow.Conflicts"/>.
/// </summary>
[Index(nameof(IssuerCoverEvidenceId), nameof(RowNumber), IsUnique = true)]
public class IssuerCoverShareCount : IssuerCoverStatementRow
{
    public virtual IssuerCoverEvidence Evidence { get; set; }

    /// <summary>Null when the count is tagged but states no readable number.</summary>
    public decimal? Value { get; set; }

    [MaxLength(32)]
    public string Unit { get; set; }

    /// <summary>The precision reported with the value, as <see cref="FinancialFact.Decimals"/>.</summary>
    public int? Decimals { get; set; }

    /// <summary>The day the shares were counted; null when the context states a span or could not be read.</summary>
    public DateOnly? AsOfDate { get; set; }
}
