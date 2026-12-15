using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// Which <see cref="Statements.BalanceSheetEvaluator"/> version last judged an issuer's stored balance sheets.
/// A lower version marks the issuer due for a targeted re-judgement.
/// </summary>
[Index(nameof(EquityIssuerId), IsUnique = true)]
public class BalanceSheetJudgementState
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public int EvaluatorVersion { get; set; }

    /// <summary>Balances that judgement suspected without proof and left served.</summary>
    public int Suspected { get; set; }

    public DateTime JudgedAt { get; set; }
}
