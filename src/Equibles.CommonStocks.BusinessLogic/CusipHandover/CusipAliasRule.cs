using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Decides whether a retired-CUSIP alias names another class. An alias resolves to the main share, so
/// it is wrong when its own registration title and the main one's disagree on being common stock.
/// </summary>
public static class CusipAliasRule
{
    /// <summary>The refusal, or null when the titles agree or one of them does not read.</summary>
    public static CusipHandoverDecision Judge(CusipHandoverEvidence evidence, string cusip)
    {
        var mainSymbol = TickerNormalizer.ArchiveSymbol(evidence.MainTicker);
        var main = CusipClassReading.Registered(evidence, evidence.MainCusip, mainSymbol);
        var old = CusipClassReading.Registered(evidence, cusip);
        if (main == null || old == null || main.IsCommon == old.IsCommon)
            return null;
        var spans = evidence.Archive.OfCusip(cusip);
        return new CusipHandoverDecision
        {
            Outcome = CusipHandoverOutcome.Refused,
            Reason = old.IsCommon
                ? CusipHandoverReason.MainNotCommon
                : CusipHandoverReason.OldNotCommon,
            FirstSettledOn = spans.Min(span => span.First),
            LastSettledOn = spans.Max(span => span.Last),
            OldClass = old,
            MainClass = main,
        };
    }

    /// <summary>
    /// The last symbol the archive states for the number that a listing, a registration or a cover page
    /// of the issuer names, or null when none does or two named symbols share the latest date. The
    /// archive closes a retired number under a placeholder, which none does.
    /// </summary>
    public static CusipSpan LastNamedSpan(CusipHandoverEvidence evidence, string cusip)
    {
        var named = evidence
            .Archive.OfCusip(cusip)
            .Where(span => IsNamed(evidence, span.Symbol))
            .ToList();
        if (named.Count == 0)
            return null;
        var last = named.Max(span => span.Last);
        var latest = named.Where(span => span.Last == last).ToList();
        return
            latest
                .Select(span => TickerNormalizer.ArchiveSymbol(span.Symbol))
                .Distinct(StringComparer.Ordinal)
                .Count() == 1
            ? latest.FirstOrDefault(span =>
                span.Symbol == TickerNormalizer.ArchiveSymbol(span.Symbol)
            ) ?? latest[0]
            : null;
    }

    // Its title need not read: an over-the-counter symbol has none.
    private static bool IsNamed(CusipHandoverEvidence evidence, string symbol)
    {
        var normalized = TickerNormalizer.ArchiveSymbol(symbol);
        return evidence.Listings.Contains(normalized)
            || evidence.Registrations.ContainsKey(normalized)
            || evidence.Statements.By(evidence.IssuerId, normalized).Count > 0;
    }
}
