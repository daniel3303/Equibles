using System.Collections.Immutable;

namespace Equibles.Fred.Data;

// The catalogue is independent of import progress. A missing series must still be recognizable by name.
public static class EcbInterestRates
{
    public const string DepositFacility = "FM.D.U2.EUR.4F.KR.DFR.LEV";
    public const string MainRefinancing = "FM.D.U2.EUR.4F.KR.MRR_RT.LEV";
    public const string MarginalLending = "FM.D.U2.EUR.4F.KR.MLFR.LEV";
    public const string EuroShortTerm = "EST.B.EU000A2X2A25.WT";

    public static ImmutableArray<int> SpotYears { get; } = [2, 3, 5, 7, 10, 30];

    // Current convergence currencies only. Regional aggregates and earlier currency histories are separate series.
    public static ImmutableArray<(string Code, string Name, string Currency)> Countries { get; } =
    [
        ("AT", "Austria", "EUR"),
        ("BE", "Belgium", "EUR"),
        ("BG", "Bulgaria", "EUR"),
        ("CY", "Cyprus", "EUR"),
        ("CZ", "Czech Republic", "CZK"),
        ("DE", "Germany", "EUR"),
        ("DK", "Denmark", "DKK"),
        ("EE", "Estonia", "EUR"),
        ("ES", "Spain", "EUR"),
        ("FI", "Finland", "EUR"),
        ("FR", "France", "EUR"),
        ("GR", "Greece", "EUR"),
        ("HR", "Croatia", "EUR"),
        ("HU", "Hungary", "HUF"),
        ("IE", "Ireland", "EUR"),
        ("IT", "Italy", "EUR"),
        ("LT", "Lithuania", "EUR"),
        ("LU", "Luxembourg", "EUR"),
        ("LV", "Latvia", "EUR"),
        ("MT", "Malta", "EUR"),
        ("NL", "Netherlands", "EUR"),
        ("PL", "Poland", "PLN"),
        ("PT", "Portugal", "EUR"),
        ("RO", "Romania", "RON"),
        ("SE", "Sweden", "SEK"),
        ("SI", "Slovenia", "EUR"),
        ("SK", "Slovakia", "EUR"),
    ];

    public static string SpotKey(int years) =>
        FormattableString.Invariant($"YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_{years}Y");

    public static string ConvergenceKey(string countryCode, string currency) =>
        $"IRS.M.{countryCode}.L.L40.CI.0000.{currency}.N.Z";

    public static string SeriesId(string key) => EuroExchangeRates.SeriesIdPrefix + key;
}
