namespace Equibles.Prices.Mcp.Captures;

// One resolved listing's row from a GetLatestClosingPrices answer, matching the table row rendered for it.
// Name is null for a secondary US symbol whose filer name belongs to the primary listing only; QuotationUnit
// is null for US listings, which are quoted in USD.
public sealed record LatestClosingPriceRow(
    Guid ListingId,
    string Symbol,
    string Name,
    bool IsVenue,
    string Currency,
    DateOnly Date,
    decimal Close,
    decimal? PreviousClose,
    decimal? Change,
    decimal? ChangePercent,
    long? Volume,
    decimal? High52Week,
    decimal? Low52Week,
    bool Short52WeekWindow,
    bool SplitLimited52WeekWindow,
    bool ChangeAcrossSplit,
    string QuotationUnit
);
