namespace Equibles.Fred.HostedService.Ecb;

// One ECB Data Portal dataflow in the curated interest-rate set, with its multi-series SDMX query key and the unit
// attribute every returned series in that dataflow must state at multiplier 0.
public sealed record EcbInterestRateDataflow(
    string Dataflow,
    string QueryKey,
    bool MonthlyPeriods,
    string UnitAttribute,
    string ExpectedUnit,
    IReadOnlyList<EcbRegisteredInterestRate> Series
);
