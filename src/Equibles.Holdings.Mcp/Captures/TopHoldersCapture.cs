using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Models;

namespace Equibles.Holdings.Mcp.Captures;

/// <summary>
/// The rows a GetTopHolders answer lists, exactly as it prints them: ranked, paged and filtered,
/// shares restated onto today's split basis, with the totals over every institution. A combined
/// view sets <see cref="CarriedFrom"/>; <see cref="ReportDates"/> is the quarter list the answer
/// resolved its date from, newest first.
/// </summary>
public sealed record TopHoldersCapture(
    EquityIssuer Stock,
    string ListedTicker,
    bool ExactListingScope,
    DateOnly ReportDate,
    DateOnly? CarriedFrom,
    IReadOnlyList<DateOnly> ReportDates,
    int TotalInstitutions,
    int TotalRows,
    int Offset,
    long TotalShares,
    long TotalValue,
    long CallShares,
    long PutShares,
    string FilterDescription,
    DateOnly? StyleAsOf,
    IReadOnlyList<TopHoldersCaptureRow> Rows,
    IReadOnlyList<HoldingsExcludedFiler> Withheld
)
{
    /// <summary>The issuer display name. Exact listing headings still use the listing ticker.</summary>
    public string CompanyName { get; init; } = Stock?.Name;

    /// <summary>The totals the rows' percentages were computed over, every institution's.</summary>
    public HeldShareTotals ShareTotals => new(TotalShares, CallShares, PutShares);
}
