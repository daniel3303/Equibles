using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// One daily check of the symbols closed companies used before. The row is what keeps the check to one a
/// day across restarts and hosts, and the only record of it that outlives the worker's log.
/// </summary>
public class CompanySymbolCheck
{
    [Key]
    public DateOnly CheckedOn { get; set; }

    public DateTime StartedAt { get; set; }

    // Null while it runs, and for good when it failed.
    public DateTime? FinishedAt { get; set; }

    public int Listings { get; set; }
}
