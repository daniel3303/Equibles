namespace Equibles.Integrations.Euronext.DelayedTrades;

// The trades files Euronext publishes per location that print lines the lane prices: the equities segment, and the
// exchange-traded segment, whose file prints funds, commodities and notes alike. Both share one row format.
public enum EuronextTradesFileKind
{
    Equities = 0,
    Funds = 1,
}
