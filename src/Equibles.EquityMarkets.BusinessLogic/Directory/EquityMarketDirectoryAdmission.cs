using Equibles.EquityMarkets.Data.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// A row the gate let through: the register line that admitted it, the share's other live lines where the decision
// weighed them, and whether it stands only on the company's own request for a line on this market or, for a line the
// company never requested, on the held share it joins.
public sealed record EquityMarketDirectoryAdmission(
    FirdsInstrumentRecord Firds,
    IReadOnlyCollection<FirdsInstrumentRecord> Lines = null,
    bool Requested = false,
    EquitySecondLineAnchor SecondLineOf = null
);
