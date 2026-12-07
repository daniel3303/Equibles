namespace Equibles.Integrations.EquiblesApi.Models;

// The company's market value as the account computes it, in USD, from the close of MarketCapCloseDate.
public class EquiblesValuation
{
    public double? MarketCap { get; set; }
    public DateOnly? MarketCapCloseDate { get; set; }

    // Set when the market value belongs to another of the company's securities (CapOnAnotherSecurity) or the
    // company has several listed share classes (MultipleShareClasses).
    public string MarketCapWithheldReason { get; set; }

    // For a listing outside the US, the market value in the currency of the company's home listing (MarketCapCurrency).
    public double? LocalMarketCap { get; set; }
    public string MarketCapCurrency { get; set; }
}
