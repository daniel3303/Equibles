using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// An active listing with the symbol of another company's delisted one, and what the numbers settled
/// under the symbol say about it (<see cref="CompanySymbolStartRule"/>).
/// </summary>
/// <param name="StartsOn">The first date the symbol can name the active listing, or null.</param>
/// <param name="Unresolved">Why there is no start, or null when there is one.</param>
/// <param name="ClosedListingId">The closed listing whose proven number settled last.</param>
/// <param name="FirstOwnDay">The first day known to be the active listing's own, or null.</param>
/// <param name="QuestionedBefore">
/// The first day whose rows are not in question: the start, or without one the day after both the closed
/// listing's last and the last settlement of a number from its time.
/// </param>
public sealed record ReusedCompanySymbol(
    EquityListingReference Listing,
    IReadOnlyList<CompanySymbolNumber> Numbers,
    DateOnly? StartsOn,
    CompanySymbolUnresolvedReason? Unresolved,
    Guid? ClosedListingId,
    DateOnly? FirstOwnDay,
    DateOnly QuestionedBefore
)
{
    /// <summary>The numbers proven to be a closed company's.</summary>
    public IEnumerable<CompanySymbolNumber> Proven =>
        Numbers.Where(number => number.Closed != null);
}
