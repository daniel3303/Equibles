using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// An active listing with the symbol of another company's delisted one, and what the numbers settled
/// under the symbol say about it (<see cref="CompanySymbolStartRule"/>).
/// </summary>
/// <param name="StartsOn">The first date the symbol can name the active listing, or null.</param>
/// <param name="Unresolved">Why there is no start, or null when there is one.</param>
/// <param name="ClosedListingId">The closed listing whose proven number settled last.</param>
/// <param name="HeldFrom">
/// The first settled day, from the start on, of a number that can be the active listing's.
/// </param>
public sealed record ReusedCompanySymbol(
    EquityListingReference Listing,
    IReadOnlyList<CompanySymbolNumber> Numbers,
    DateOnly? StartsOn,
    CompanySymbolUnresolvedReason? Unresolved,
    Guid? ClosedListingId,
    DateOnly? HeldFrom
)
{
    /// <summary>The numbers proven to be a closed company's.</summary>
    public IEnumerable<CompanySymbolNumber> Proven =>
        Numbers.Where(number => number.Holder == SymbolNumberHolder.Closed);

    /// <summary>
    /// The first day whose rows are not in question, or null when every day's are: once a number that
    /// can be the active listing's settled, or, without a start, after the last number that is not.
    /// </summary>
    public DateOnly? QuestionedBefore =>
        StartsOn != null
            ? HeldFrom
            : Numbers
                .Where(number => number.Holder != SymbolNumberHolder.Own)
                .Max(number => (DateOnly?)number.LastSettledOn)
                ?.AddDays(1)
                ?? DateOnly.MinValue;
}
