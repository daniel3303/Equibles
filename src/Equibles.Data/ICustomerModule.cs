namespace Equibles.Data;

/// <summary>
/// Marker for modules holding customer state: accounts, billing, support and what
/// customers create. These map to the customer context / database. Company and
/// market data is <see cref="IFinancialModule"/>, whoever owns the code: what
/// decides is the data, never the license. The OSS foundation defines the marker
/// so the shared registration helpers can select by it; the OSS tree itself ships
/// no customer modules.
/// </summary>
public interface ICustomerModule : IModuleConfiguration { }
