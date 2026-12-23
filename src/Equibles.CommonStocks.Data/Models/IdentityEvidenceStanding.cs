namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// Whether an observation may count as evidence of a security, judged by its feed from the type
/// fields the source states and never from a name or a ticker.
/// </summary>
public enum IdentityEvidenceStanding
{
    Qualifying = 1,

    /// <summary>The source states no security type for the row, or leaves a type field out.</summary>
    SecurityTypeNotStated = 2,

    /// <summary>The row's stated type fields disagree, such as an equity asset class on a swap line.</summary>
    SecurityTypeConflict = 3,
}
