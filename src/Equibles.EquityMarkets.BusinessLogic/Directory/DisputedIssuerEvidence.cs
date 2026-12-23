using Equibles.EquityMarkets.Data.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// Registers disagree on an ISIN's issuer and GLEIF maps the ISIN to none: another register's live line names the issuer
// a verified listing already holds the security under, so the row joins that issuer instead of opening a second one.
public sealed record DisputedIssuerEvidence(FirdsInstrumentRecord IssuerLine, Guid IssuerId);
