using System.ComponentModel.DataAnnotations;
using Equibles.Sec.FinancialFacts.Data.Enums;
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

    /// <summary>
    /// Null when the tag states no number, or, with <see cref="CoverFieldConflict.ShareCount"/>, none that is valid.
    /// </summary>
    public decimal? Value { get; set; }

    /// <summary>"shares" when the unit is proven to be <c>xbrli:shares</c>; null otherwise.</summary>
    [MaxLength(32)]
    public string Unit { get; set; }

    /// <summary>The precision reported with the value, as <see cref="FinancialFact.Decimals"/>.</summary>
    public int? Decimals { get; set; }

    /// <summary>The day the shares were counted; null when the context states a span or could not be read.</summary>
    public DateOnly? AsOfDate { get; set; }
}
