using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Gleif.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

internal sealed record FirdsIssuerResolution(
    GleifIssuerIdentity Winner,
    GleifIssuerIdentity RegisterIssuer,
    string Reason,
    string OtherIsin,
    FirdsInstrumentRecord Corroboration = null,
    bool RepeatedDisagreement = false
);
