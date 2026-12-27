using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

/// <summary>One line of a venue that evidence says another ISIN of the same company and share class replaced.</summary>
public sealed record EquityListingSuccessionInput
{
    public string MarketIdentifierCode { get; init; }
    public string ReplacedIsin { get; init; }
    public string SuccessorIsin { get; init; }

    // The replaced line's symbol where the evidence states it; a line recorded under another one is refused.
    public string StatedTicker { get; init; }
    public EquityListingSuccessionEvidence Evidence { get; init; }
    public string EvidenceSource { get; init; }
    public DateOnly EffectiveOn { get; init; }
}
