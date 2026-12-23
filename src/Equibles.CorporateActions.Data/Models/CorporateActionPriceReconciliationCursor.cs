using System.ComponentModel.DataAnnotations;

namespace Equibles.CorporateActions.Data.Models;

/// <summary>
/// Durable round-robin frontier for the capped corporate-action price reconciliation queue.
/// Advancing on selection prevents an unresolvable provider series from permanently starving
/// every pending series ordered after it.
/// </summary>
public class CorporateActionPriceReconciliationCursor
{
    public const string DefaultName = "CorporateActions.PriceReconciliation";

    /// <summary>
    /// The row of the daily round over the series with a new split. Its <see cref="UpdatedAt"/> holds that day at midnight
    /// UTC, not the time of the last move.
    /// </summary>
    public const string NewSplitsName = "CorporateActions.PriceReconciliation.NewSplits";

    [Key]
    [MaxLength(100)]
    public string Name { get; set; }

    public Guid? LastEquityListingId { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
