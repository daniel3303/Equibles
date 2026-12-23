using Equibles.CommonStocks.Data.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// A held share a second line may join (EquityIssuerRepository.GetSecondLineAnchors), with its company's LEI where stored.
public sealed record EquitySecondLineAnchor(
    Guid SecurityId,
    string Isin,
    string LegalEntityIdentifier,
    EquitySecurityKind SecurityType
);
