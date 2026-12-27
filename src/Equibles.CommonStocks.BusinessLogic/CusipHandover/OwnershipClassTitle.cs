using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// The class a Schedule 13D or 13G filer names on its cover page, with the kind the caller
/// classified the title as.
/// </summary>
public sealed record OwnershipClassTitle(string FilerCik, string Title, ListedSecurityType Kind);
