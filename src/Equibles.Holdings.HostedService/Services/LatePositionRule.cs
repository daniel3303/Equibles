using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>One old number in one filing. The quarter hold always came from raw counts.</summary>
internal static class LatePositionRule
{
    internal sealed record Evidence(
        bool Complete,
        bool Held,
        bool Ready,
        decimal? LivePrice,
        decimal? PriorPrice,
        IReadOnlyList<LateCusipSplitEvent> Splits,
        long? LastCount,
        decimal? ReceiptRatio,
        bool Carry
    );

    internal static void Judge(LateCusipPosition row, Evidence evidence)
    {
        row.CarriesOffPrice = evidence.Carry;
        row.LivePrice = evidence.LivePrice;
        row.PriorPrice = evidence.PriorPrice;
        row.AdjustedShares = row.RawShares;
        row.PublishedShares = 0;
        row.PublishedFiledValue = null;
        row.SplitFactor = null;
        var dollars = row.FilingDate >= FiledValueScale.WholeDollarEffectiveDate;
        var raw = new LateCusipHolding(row.RawShares, row.RawValue ?? 0, dollars);
        row.InDollars = row.RawShares > 0 ? raw.NearestUnit(evidence.LivePrice).Value : dollars;
        row.Reason = Decide(row, raw, evidence);
        if (
            row.Reason
            is not (
                LatePositionReason.Fit
                or LatePositionReason.Stale
                or LatePositionReason.Provisional
                or LatePositionReason.Untested
            )
        )
            return;

        row.PublishedShares = row.AdjustedShares;
        // A screening unit cannot on its own change a dollar amount or enable a filed fallback.
        if (row.InDollars == dollars || row.UnitCorroborated)
        {
            var value = (raw with { IsInDollars = row.InDollars }).Dollars;
            if (value is > 0 and <= long.MaxValue)
                row.PublishedFiledValue = (long)value;
        }
    }

    private static LatePositionReason Decide(
        LateCusipPosition row,
        LateCusipHolding raw,
        Evidence evidence
    )
    {
        if (!evidence.Complete)
            return LatePositionReason.Pending;
        if (evidence.Held)
            return LatePositionReason.Held;
        if (!row.SourceComplete || row.RawShares <= 0)
            return LatePositionReason.Pending;

        var live = evidence.LivePrice;
        var price = (raw with { IsInDollars = row.InDollars }).Price;
        if (live is > 0 && raw.UnflooredPrice is > 0 && evidence.ReceiptRatio is > 0 and not 1)
        {
            var ratio = raw.UnflooredPrice.Value / live.Value;
            if (
                !Near(ratio, 1, 0.1m)
                && (
                    Near(ratio, evidence.ReceiptRatio, 0.1m)
                    || Near(ratio, 1 / evidence.ReceiptRatio, 0.1m)
                )
            )
                return LatePositionReason.UnitsUnclear;
        }

        if (evidence.Splits.Count > 0)
        {
            var factor = evidence.Splits.Aggregate((decimal?)1, (sum, split) => sum * split.Ratio);
            if (factor is not > 0)
                return LatePositionReason.UnitsUnclear;
            if (!LateCusipRule.HasSameBasis(factor.Value, 1) && !SameBasis(price, live))
            {
                var frozen =
                    row.RawShares >= 100
                    && row.RawShares == evidence.LastCount
                    && evidence.Splits.All(split => split.IsConfirmed);
                if (!frozen && !SameBasis(price / factor, live))
                    return LatePositionReason.UnitsUnclear;
                var adjusted = Math.Round(
                    row.RawShares * factor.Value,
                    MidpointRounding.AwayFromZero
                );
                if (adjusted is < 1 or > long.MaxValue)
                    return LatePositionReason.UnitsUnclear;
                row.SplitFactor = factor;
                row.AdjustedShares = (long)adjusted;
                price = price * row.RawShares / row.AdjustedShares;
            }
        }

        if (Near(price, live, 0.10m))
        {
            row.CarriesOffPrice = false;
            return evidence.Ready ? LatePositionReason.Fit : LatePositionReason.Provisional;
        }
        if (evidence.Carry)
            return LatePositionReason.Carried;
        if (!evidence.Ready)
            return LatePositionReason.Pending;
        if (price == null || live == null)
            return LatePositionReason.Untested;
        if (Near(price, evidence.PriorPrice, 0.02m))
            return LatePositionReason.Stale;
        row.CarriesOffPrice = true;
        return LatePositionReason.OffPrice;
    }

    private static bool SameBasis(decimal? value, decimal? reference) =>
        value is { } price && reference is { } live && LateCusipRule.HasSameBasis(price, live);

    private static bool Near(decimal? value, decimal? reference, decimal tolerance) =>
        value is > 0
        && reference is > 0
        && Math.Abs(value.Value - reference.Value) <= tolerance * reference.Value;

    // A companion reported in thousands needs the same dollar safeguard as the old leg.
    // Agreement between the two raw reports can prove a duplicate even when neither
    // figure is sufficiently corroborated to publish as a dollar value.
    internal static void Pair(LateCusipPosition old, LateCusipPosition live)
    {
        if (live.Repaired || live.RawShares <= 0 || live.RawValue is not > 0)
            return;
        var dollars = live.FilingDate >= FiledValueScale.WholeDollarEffectiveDate;
        var raw = new LateCusipHolding(live.RawShares, live.RawValue.Value, dollars);
        live.InDollars = raw.NearestUnit(old.LivePrice).Value;
        var amount = (raw with { IsInDollars = live.InDollars }).Dollars;
        live.PublishedFiledValue =
            (live.InDollars == dollars || live.UnitCorroborated)
            && amount is > 0 and <= long.MaxValue
                ? (long)amount
                : null;

        if (
            old.PublishedShares <= 0
            || old.PublishedShares != live.PublishedShares
            || old.RawValue is not > 0
            || old.InDollars != live.InDollars
            || old.RawValue != live.RawValue
            || !LateSourcePart.Agrees(old.SourceLegs, live.SourceLegs)
        )
            return;
        old.Reason = LatePositionReason.Duplicate;
        old.PublishedShares = 0;
        old.PublishedFiledValue = null;
    }
}
