using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// What the handover rule says about one number a company held under a former symbol: whether it is
/// the main share's earlier number. Derived, and it changes no identity by itself. A row outlives
/// the claim it judged and is then no longer judged, so it records why the number moved.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(ListedTicker), nameof(Cusip), IsUnique = true)]
[Index(nameof(EvaluatedAt))]
public class CusipHandoverVerdict
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    public virtual EquityIssuer Issuer { get; set; }

    /// <summary>The former symbol as the claim or listing spells it; empty for a retired-CUSIP alias.</summary>
    [Required(AllowEmptyStrings = true)]
    [MaxLength(32)]
    public string ListedTicker { get; set; }

    [Required]
    [MaxLength(9)]
    public string Cusip { get; set; }

    /// <summary>Null until evaluated, as are <see cref="Reason"/>, <see cref="RuleVersion"/> and <see cref="EvaluatedAt"/>.</summary>
    public CusipHandoverOutcome? Verdict { get; set; }

    public CusipHandoverReason? Reason { get; set; }

    /// <summary>Null when the evaluation ended before ownership was proven.</summary>
    public CusipHandoverProof? ProofKind { get; set; }

    /// <summary>How the number leads to the main symbol; null when no handover was reached.</summary>
    [MaxLength(64)]
    public string HandoverPath { get; set; }

    /// <summary>First settlement day under the symbol; null when the archive never states the pair.</summary>
    public DateOnly? FirstSettledOn { get; set; }

    /// <summary>Last settlement day of the stretch, further symbols of the same number included.</summary>
    public DateOnly? LastSettledOn { get; set; }

    [MaxLength(9)]
    public string NextCusip { get; set; }

    /// <summary>Set without <see cref="NextCusip"/> when only dates join the two symbols.</summary>
    public DateOnly? NextStartsOn { get; set; }

    /// <summary>Kind, class letter and source of the old number's reading; null when unread.</summary>
    [MaxLength(48)]
    public string OldClass { get; set; }

    [MaxLength(48)]
    public string MainClass { get; set; }

    /// <summary>First 8-K with Item 1.03 inside the stretch; null when none was found.</summary>
    public DateOnly? BankruptcyOn { get; set; }

    /// <summary>The day through which the list of 8-K items is read; null when it was not read whole.</summary>
    public DateOnly? BankruptcyCheckedThrough { get; set; }

    /// <summary>Another number that took the symbol straight after; null when none did.</summary>
    [MaxLength(9)]
    public string FollowerCusip { get; set; }

    /// <summary>Null when nothing says the number is another security's.</summary>
    public CusipWithdrawalProof? WithdrawalProof { get; set; }

    public int? RuleVersion { get; set; }

    public DateTime? EvaluatedAt { get; set; }
}
