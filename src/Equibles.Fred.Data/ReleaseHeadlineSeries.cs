namespace Equibles.Fred.Data;

// The one series people quote when a release that updates several comes out. At most one per release, and a release with
// several series and none here has no headline. Statistical agencies lead with the all-items index, not the core one.
public static class ReleaseHeadlineSeries
{
    private static readonly IReadOnlySet<string> SeriesIds = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "CPIAUCSL", // Consumer Price Index
        "PPIFIS", // Producer Price Index
        "PAYEMS", // Employment Situation
        "A191RL1Q225SBEA", // Gross Domestic Product: the annualized real growth rate
        "PCEPI", // Personal Income and Outlays
        "DFEDTARU", // FOMC Press Release
        "INDPRO", // Industrial Production and Capacity Utilization
        "WALCL", // Factors Affecting Reserve Balances
        "M2SL", // Money Stock Measures
        "HOUST", // New Residential Construction
        "HSN1F", // New Residential Sales
        "UMCSENT", // Surveys of Consumers
        "ICSA", // Unemployment Insurance Weekly Claims
        "MORTGAGE30US", // Primary Mortgage Market Survey
        "JTSJOL", // Job Openings and Labor Turnover Survey
        "DGS10", // Selected Interest Rates
        "T10Y2Y", // Interest Rate Spreads
        "DTWEXBGS", // Foreign Exchange Rates
        "NFCI", // Chicago Fed National Financial Conditions Index
        "BAMLH0A0HYM2", // ICE BofA Indices
        "STATCAN-V41690973", // Canada: Consumer Price Index
        "STATCAN-V2062811", // Canada: Labour Force Survey
    };

    // The headline among the series one release updates, or null.
    public static string Of(IReadOnlyCollection<string> releaseSeriesIds)
    {
        if (releaseSeriesIds.Count == 1)
            return releaseSeriesIds.First();
        var curated = releaseSeriesIds.Where(SeriesIds.Contains).Take(2).ToList();
        return curated.Count == 1 ? curated[0] : null;
    }
}
