using Equibles.CommonStocks.Data.Models;

namespace Equibles.Finra.BusinessLogic.Models;

/// <summary>One line whose symbol no other listing contests, with the dates it may take rows on.</summary>
/// <param name="Listing">The line under its exact symbol.</param>
/// <param name="Active">Whether the line still trades; a withdrawn one keeps its history and files nothing new.</param>
/// <param name="Start">The first day the line's own identifier had the symbol to itself.</param>
/// <param name="HeldElsewhere">The recorded spans, both ends included, in which the symbol named another listing.</param>
/// <param name="FiledElsewhere">The settlements a withdrawn US listing of the symbol holds a row for.</param>
public sealed record OverTheCounterLine(
    EquityListingReference Listing,
    bool Active,
    DateOnly Start,
    IReadOnlyList<(DateOnly From, DateOnly Through)> HeldElsewhere,
    IReadOnlySet<DateOnly> FiledElsewhere
)
{
    /// <summary>Whether FINRA's record of the symbol for the date is this line's.</summary>
    public bool Takes(DateOnly date) =>
        date >= Start
        && !HeldElsewhere.Any(span => span.From <= date && date <= span.Through)
        && !FiledElsewhere.Contains(date);
}
