using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// When a company's restated years of revenue were last looked up in its releases
/// (<see cref="ReleaseStatedRevenue"/>), whether it had any or not. The sweep takes the oldest first, so a
/// restart costs it nothing.
/// </summary>
public class RestatedRevenueCheck
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid EquityIssuerId { get; set; }

    public DateTime CheckedAt { get; set; }
}
