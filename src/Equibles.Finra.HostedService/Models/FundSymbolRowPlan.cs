using Equibles.Sec.Data.Models;

namespace Equibles.Finra.HostedService.Models;

/// <summary>Where the rows dated before one fund listing's start go.</summary>
/// <param name="TargetListingId">The earlier company's listing, or null when none is proven.</param>
/// <param name="EarlierSpans">The spans of the symbol's earlier numbers.</param>
/// <param name="Destination">What the earlier company's listing says about rows moved to it.</param>
public sealed record FundSymbolRowPlan(
    Guid FundListingId,
    Guid FundIssuerId,
    string Ticker,
    DateOnly StartsOn,
    Guid? EarlierIssuerId,
    Guid? TargetListingId,
    IReadOnlyCollection<FailToDeliverCusipSpan> EarlierSpans,
    DestinationStarts Destination
);
