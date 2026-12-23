using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.Data;

/// <summary>
/// The per-share evidence a split row should carry, dated by the last filing it rests on; null
/// evidence means the comparatives cannot tell.
/// </summary>
public readonly record struct SplitPerShareVerdict(
    StockSplit Split,
    StockSplitPerShareEvidence? Evidence,
    DateOnly? AsOf
);
