using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// One symbol's newest row in the issuer's cover-page 12(b) table, with the kind the caller
/// classified its title as.
/// </summary>
public sealed record RegisteredSecurity(
    string Symbol,
    string Title,
    ListedSecurityType Kind,
    bool IsAmericanDepositary,
    string AccessionNumber
);
