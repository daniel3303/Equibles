using System.Globalization;
using Equibles.Fred.Data;

namespace Equibles.Fred.HostedService.Ecb;

// Curated ECB European interest-rate and government-bond-yield catalogue (37 active series across FM, EST, YC and IRS)
// and SDMX-JSON parser with per-dataflow frequency, unit and multiplier validation.
public static class EcbInterestRateSources
{
    public const string SeriesIdPrefix = EuroExchangeRates.SeriesIdPrefix;
    public const string EuroAreaCountryCode = "EZ";
    public const string Units = "Percent";
    public const string SeasonalAdjustment = "NSA";

    public const string FmDataflow = "FM";
    public const string EstDataflow = "EST";
    public const string YcDataflow = "YC";
    public const string IrsDataflow = "IRS";

    public static readonly EcbInterestRateDataflow PolicyRates = new(
        FmDataflow,
        "D.U2.EUR.4F.KR.DFR+MRR_RT+MLFR.LEV",
        MonthlyPeriods: false,
        UnitAttribute: "UNIT",
        ExpectedUnit: "PCPA",
        [
            new(
                FmDataflow,
                "FM.D.U2.EUR.4F.KR.DFR.LEV",
                "D",
                "D",
                EuroAreaCountryCode,
                "ECB Deposit Facility Rate"
            ),
            // MRR_RT carries continuous main refinancing rate history across variable- and fixed-rate tender regimes.
            new(
                FmDataflow,
                "FM.D.U2.EUR.4F.KR.MRR_RT.LEV",
                "D",
                "D",
                EuroAreaCountryCode,
                "ECB Main Refinancing Operations Rate"
            ),
            new(
                FmDataflow,
                "FM.D.U2.EUR.4F.KR.MLFR.LEV",
                "D",
                "D",
                EuroAreaCountryCode,
                "ECB Marginal Lending Facility Rate"
            ),
        ]
    );

    public static readonly EcbInterestRateDataflow EuroShortTermRate = new(
        EstDataflow,
        "B.EU000A2X2A25.WT",
        MonthlyPeriods: false,
        UnitAttribute: "UNIT_MEASURE",
        ExpectedUnit: "PC",
        [
            new(
                EstDataflow,
                "EST.B.EU000A2X2A25.WT",
                "B",
                "D",
                EuroAreaCountryCode,
                "Euro Short-Term Rate (€STR)"
            ),
        ]
    );

    public static readonly EcbInterestRateDataflow YieldCurveSpotRates = new(
        YcDataflow,
        "B.U2.EUR.4F.G_N_A.SV_C_YM.SR_2Y+SR_3Y+SR_5Y+SR_7Y+SR_10Y+SR_30Y",
        MonthlyPeriods: false,
        UnitAttribute: "UNIT",
        ExpectedUnit: "PCPA",
        [
            SpotRate("2Y", "2-Year"),
            SpotRate("3Y", "3-Year"),
            SpotRate("5Y", "5-Year"),
            SpotRate("7Y", "7-Year"),
            SpotRate("10Y", "10-Year"),
            SpotRate("30Y", "30-Year"),
        ]
    );

    // All 27 EU member states' monthly 10-year Maastricht convergence bond yields in their current convergence
    // currency. Regional aggregates (D0, I10, I9, U2, V5), former member GB, and pre-euro national-currency histories
    // such as BG/BGN are excluded rather than stitched.
    public static readonly EcbInterestRateDataflow ConvergenceBondYields = new(
        IrsDataflow,
        "M..L.L40.CI.0000..N.Z",
        MonthlyPeriods: true,
        UnitAttribute: "UNIT",
        ExpectedUnit: "PC",
        [
            ConvergenceYield("AT", "Austria", "EUR"),
            ConvergenceYield("BE", "Belgium", "EUR"),
            ConvergenceYield("BG", "Bulgaria", "EUR"),
            ConvergenceYield("CY", "Cyprus", "EUR"),
            ConvergenceYield("CZ", "Czech Republic", "CZK"),
            ConvergenceYield("DE", "Germany", "EUR"),
            ConvergenceYield("DK", "Denmark", "DKK"),
            ConvergenceYield("EE", "Estonia", "EUR"),
            ConvergenceYield("ES", "Spain", "EUR"),
            ConvergenceYield("FI", "Finland", "EUR"),
            ConvergenceYield("FR", "France", "EUR"),
            ConvergenceYield("GR", "Greece", "EUR"),
            ConvergenceYield("HR", "Croatia", "EUR"),
            ConvergenceYield("HU", "Hungary", "HUF"),
            ConvergenceYield("IE", "Ireland", "EUR"),
            ConvergenceYield("IT", "Italy", "EUR"),
            ConvergenceYield("LT", "Lithuania", "EUR"),
            ConvergenceYield("LU", "Luxembourg", "EUR"),
            ConvergenceYield("LV", "Latvia", "EUR"),
            ConvergenceYield("MT", "Malta", "EUR"),
            ConvergenceYield("NL", "Netherlands", "EUR"),
            ConvergenceYield("PL", "Poland", "PLN"),
            ConvergenceYield("PT", "Portugal", "EUR"),
            ConvergenceYield("RO", "Romania", "RON"),
            ConvergenceYield("SE", "Sweden", "SEK"),
            ConvergenceYield("SI", "Slovenia", "EUR"),
            ConvergenceYield("SK", "Slovakia", "EUR"),
        ]
    );

    public static readonly IReadOnlyList<EcbInterestRateDataflow> Dataflows =
    [
        PolicyRates,
        EuroShortTermRate,
        YieldCurveSpotRates,
        ConvergenceBondYields,
    ];

    public static readonly IReadOnlyList<EcbRegisteredInterestRate> Registered = Dataflows
        .SelectMany(dataflow => dataflow.Series)
        .ToList();

    private static readonly Dictionary<string, EcbInterestRateDataflow> DataflowsById =
        Dataflows.ToDictionary(dataflow => dataflow.Dataflow, StringComparer.Ordinal);

    private static readonly Dictionary<
        string,
        Dictionary<string, EcbRegisteredInterestRate>
    > RegisteredByDataflow = Dataflows.ToDictionary(
        dataflow => dataflow.Dataflow,
        dataflow =>
            dataflow.Series.ToDictionary(series => series.SourceKey, StringComparer.Ordinal),
        StringComparer.Ordinal
    );

    public static Uri ObservationsAddress(EcbInterestRateDataflow dataflow, DateOnly? from) =>
        ObservationsAddress(dataflow, dataflow.QueryKey, from);

    public static Uri ObservationsAddress(
        EcbInterestRateDataflow dataflow,
        EcbRegisteredInterestRate series,
        DateOnly? from
    ) => ObservationsAddress(dataflow, series.SourceKey, from);

    public static IReadOnlyDictionary<string, IReadOnlyList<IndicatorPoint>> ParseObservations(
        string dataflowId,
        string json
    ) =>
        DataflowsById.TryGetValue(dataflowId, out var dataflow)
            ? ParseObservations(dataflow, json)
            : throw new ArgumentException(
                $"Unknown ECB interest-rate dataflow '{dataflowId}'.",
                nameof(dataflowId)
            );

    public static IReadOnlyDictionary<string, IReadOnlyList<IndicatorPoint>> ParseObservations(
        EcbInterestRateDataflow dataflow,
        string json
    )
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, IReadOnlyList<IndicatorPoint>>();

        var registeredInFlow = RegisteredByDataflow[dataflow.Dataflow];
        var decoded = EcbSdmxDecoder.Read(json, dataflow.Dataflow, dataflow.MonthlyPeriods);
        var result = new Dictionary<string, IReadOnlyList<IndicatorPoint>>(StringComparer.Ordinal);
        // Wildcard IRS responses also carry regional aggregates (D0, I10, I9, U2, V5), GB, and historical
        // pre-accession national-currency series (BG/BGN); leave every non-registered key out.
        foreach (var series in decoded.Where(series => registeredInFlow.ContainsKey(series.Key)))
        {
            var registered = registeredInFlow[series.Key];

            var frequency = series.Dimension("FREQ").Id;
            if (frequency != registered.SourceFrequency)
            {
                throw new InvalidDataException(
                    $"The ECB answered {series.Key} at frequency '{frequency}' rather than '{registered.SourceFrequency}'."
                );
            }

            var unit = series.Attribute(dataflow.UnitAttribute).Id;
            if (unit != dataflow.ExpectedUnit)
            {
                throw new InvalidDataException(
                    $"The ECB stated {series.Key} with {dataflow.UnitAttribute}='{unit}' rather than '{dataflow.ExpectedUnit}'."
                );
            }

            var multiplier = series.Attribute("UNIT_MULT").Id;
            if (multiplier != "0")
            {
                throw new InvalidDataException(
                    $"The ECB stated {series.Key} with UNIT_MULT='{multiplier}' rather than '0'."
                );
            }

            if (!result.TryAdd(series.Key, series.Points))
            {
                throw new InvalidDataException(
                    $"The ECB answered duplicate series '{series.Key}'."
                );
            }
        }

        return result;
    }

    private static Uri ObservationsAddress(
        EcbInterestRateDataflow dataflow,
        string key,
        DateOnly? from
    )
    {
        var periodFormat = dataflow.MonthlyPeriods ? "yyyy-MM" : "yyyy-MM-dd";
        var start = from is { } date
            ? $"&startPeriod={date.ToString(periodFormat, CultureInfo.InvariantCulture)}"
            : "";
        return EcbDataPortal.DataUrl(dataflow.Dataflow, key, $"format=jsondata{start}");
    }

    private static EcbRegisteredInterestRate SpotRate(string tenorCode, string tenorLabel) =>
        new(
            YcDataflow,
            $"YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_{tenorCode}",
            "B",
            "D",
            EuroAreaCountryCode,
            $"Euro Area AAA Government Bond Spot Rate, {tenorLabel}"
        );

    private static EcbRegisteredInterestRate ConvergenceYield(
        string countryCode,
        string countryName,
        string currency
    ) =>
        new(
            IrsDataflow,
            $"IRS.M.{countryCode}.L.L40.CI.0000.{currency}.N.Z",
            "M",
            "M",
            countryCode,
            $"{countryName} 10-Year Government Bond Yield (Convergence)"
        );
}
