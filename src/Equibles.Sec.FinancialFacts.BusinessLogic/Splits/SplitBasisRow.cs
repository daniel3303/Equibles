using Equibles.CorporateActions.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>The event definition and the listing evidence used to scope it, independent of mutable captured rows.</summary>
public sealed record SplitBasisRow(
    Guid Id,
    Guid? ListingId,
    DateOnly EffectiveDate,
    decimal Numerator,
    decimal Denominator,
    StockSplitSource Source,
    StockSplitShareCountEvidence? ShareCountEvidence,
    DateOnly? ShareCountEvidenceAsOf,
    StockSplitPerShareEvidence? PerShareEvidence,
    DateOnly? PerShareEvidenceAsOf,
    bool? DepositaryRatioOnly = null
)
{
    internal (
        Guid Id,
        Guid? Listing,
        DateOnly Date,
        decimal Numerator,
        decimal Denominator,
        StockSplitSource Source
    ) Definition => (Id, ListingId, EffectiveDate, Numerator, Denominator, Source);

    internal static SplitBasisRow Of(StockSplit row) =>
        new(
            row.Id,
            row.EquityListingId,
            row.EffectiveDate,
            row.Numerator,
            row.Denominator,
            row.Source,
            row.ShareCountEvidence,
            row.ShareCountEvidenceAsOf,
            row.PerShareEvidence,
            row.PerShareEvidenceAsOf,
            row.DepositaryRatioOnly
        );
}
