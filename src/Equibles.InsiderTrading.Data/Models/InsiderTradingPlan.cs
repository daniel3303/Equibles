using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Data.Models;

/// <summary>
/// A trading arrangement a director or officer adopted or terminated, as the issuer's 10-Q or
/// 10-K discloses it under Regulation S-K Item 408(a). One row per arrangement and action, read
/// from the report's own tags; a value the report does not tag is null. This is the plan itself,
/// stated once in the quarter it changed, not the trades later made under it.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(FilingDate))]
[Index(nameof(EquityIssuerId), nameof(PeriodEnd))]
public class InsiderTradingPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    /// <summary>Accession number of the report that states the arrangement.</summary>
    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    public DateOnly FilingDate { get; set; }

    /// <summary>End of the fiscal period the report covers; the arrangement changed within it.</summary>
    public DateOnly PeriodEnd { get; set; }

    /// <summary>The individual's name as the report states it. Not linked to a Form 4 filer.</summary>
    [Required]
    [MaxLength(256)]
    public string InsiderName { get; set; }

    [MaxLength(256)]
    public string InsiderTitle { get; set; }

    public InsiderTradingPlanAction Action { get; set; }

    /// <summary>
    /// True when the arrangement is meant to satisfy the Rule 10b5-1(c) affirmative defense; false
    /// for the other written arrangements Item 408 calls non-Rule 10b5-1.
    /// </summary>
    public bool IsRule10b5One { get; set; }

    public DateOnly? AdoptionDate { get; set; }

    public DateOnly? TerminationDate { get; set; }

    public DateOnly? ExpirationDate { get; set; }

    public int? DurationDays { get; set; }

    /// <summary>Aggregate number of securities to be bought or sold under the arrangement.</summary>
    public decimal? Shares { get; set; }

    /// <summary>
    /// The report's own description of the material terms, as plain text. Whether the arrangement
    /// buys or sells is stated only here.
    /// </summary>
    [MaxLength(4000)]
    public string Terms { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
