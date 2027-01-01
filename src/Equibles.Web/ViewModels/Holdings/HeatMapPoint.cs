namespace Equibles.Web.ViewModels.Holdings;

public class HeatMapPoint
{
    public Guid CommonStockId { get; set; }

    // Set for an exchange-traded product, which ranks apart from its issuer's other rows.
    public Guid? EquityListingId { get; set; }
    public string Ticker { get; set; }
    public string Name { get; set; }
    public int CurrentFilerCount { get; set; }
    public long CurrentValue { get; set; }
    public double ConvictionScore { get; set; }
    public double NetConvictionPct { get; set; }
    public double RetentionPct { get; set; }
    public double UniversePct { get; set; }
}
