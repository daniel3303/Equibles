namespace Equibles.Integrations.EquiblesApi.Models;

public class EquiblesSplit
{
    public DateOnly EffectiveDate { get; set; }
    public decimal Numerator { get; set; }
    public decimal Denominator { get; set; }

    // Whether the API's stored price history is already restated for this split; until it is, a refetch would
    // return the pre-split basis.
    public bool PriceHistoryAdjusted { get; set; }
}
