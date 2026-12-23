using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>
/// The security kinds a second line (<see cref="EquityListing.IsSecondLine"/>) may join: a company's own shares and trust
/// units, and a security not classified yet. The admission, the write under its locks and the withdrawal all read this one
/// list, so a security classified later as a receipt or a fund loses its second lines with the next pass.
/// </summary>
public static class EquitySecondLineAnchorKinds
{
    public static readonly IReadOnlyList<EquitySecurityKind> All =
    [
        EquitySecurityKind.Unknown,
        EquitySecurityKind.OrdinaryShare,
        EquitySecurityKind.PreferredShare,
        EquitySecurityKind.Other,
        EquitySecurityKind.TrustUnit,
    ];
}
