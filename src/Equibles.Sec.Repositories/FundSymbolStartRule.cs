using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

/// <summary>
/// Decides which rows filed under a fund's symbol are dated before the fund listed under it, and
/// whether one earlier company is proven to have held the symbol on a row's date.
/// </summary>
public static class FundSymbolStartRule
{
    public const int GraceDays = ReusedSymbolClaims.GraceDays;

    public static DateOnly StartsOn(DateOnly firstTradedOn) => firstTradedOn.AddDays(-GraceDays);

    /// <summary>
    /// The first date a row may carry and still be the fund's. A row that covers several days counts
    /// from its last one, as the imports admit it.
    /// </summary>
    public static DateOnly FirstOwnDate(DateOnly startsOn, int daysCovered) =>
        startsOn.AddDays(1 - daysCovered);

    /// <summary>
    /// Whether one number settled under the symbol on both sides of the start: the security traded
    /// before the first stored price, so that price is not its first trading day.
    /// </summary>
    public static bool IsContradicted(
        DateOnly startsOn,
        IEnumerable<FailToDeliverCusipSpan> spans
    ) => ContradictedFrom(startsOn, spans) != null;

    /// <summary>
    /// The first date the numbers that contradict the start may have traded on, grace included, or
    /// null when none does.
    /// </summary>
    public static DateOnly? ContradictedFrom(
        DateOnly startsOn,
        IEnumerable<FailToDeliverCusipSpan> spans
    ) =>
        spans
            .Where(span => span.FirstSettledOn < startsOn && span.LastSettledOn >= startsOn)
            .Min(span => (DateOnly?)span.FirstSettledOn)
            ?.AddDays(-GraceDays);

    public static List<FailToDeliverCusipSpan> EarlierSpans(
        DateOnly startsOn,
        IEnumerable<FailToDeliverCusipSpan> spans
    ) => spans.Where(span => span.LastSettledOn < startsOn).ToList();

    /// <summary>
    /// The one issuer every earlier span's number resolves to, or null when a number is unknown,
    /// two issuers are named, or the issuer is the fund's own.
    /// </summary>
    public static Guid? EarlierIssuer(
        Guid fundIssuerId,
        IReadOnlyCollection<FailToDeliverCusipSpan> earlierSpans,
        ILookup<string, Guid> issuersByCusip
    )
    {
        if (earlierSpans.Any(span => !issuersByCusip.Contains(span.Cusip)))
            return null;
        var issuers = earlierSpans
            .SelectMany(span => issuersByCusip[span.Cusip])
            .Distinct()
            .Take(2)
            .ToList();
        return issuers.Count == 1 && issuers[0] != fundIssuerId ? issuers[0] : null;
    }

    /// <summary>
    /// The earlier issuer's only US listing spelled exactly as the fund's symbol, or null. A listing
    /// that matches only without separators is another line.
    /// </summary>
    public static Guid? TargetListing(
        string ticker,
        IEnumerable<(Guid Id, string Ticker)> earlierIssuerUsListings
    )
    {
        var matches = earlierIssuerUsListings
            .Where(listing => string.Equals(listing.Ticker, ticker, StringComparison.Ordinal))
            .Take(2)
            .ToList();
        return matches.Count == 1 ? matches[0].Id : null;
    }

    /// <summary>
    /// Whether the date lies within the grace of one span. The stretch between two spans is not
    /// covered: nothing shows who held the symbol then.
    /// </summary>
    public static bool IsCovered(DateOnly date, IEnumerable<FailToDeliverCusipSpan> earlierSpans) =>
        earlierSpans.Any(span =>
            date >= span.FirstSettledOn.AddDays(-GraceDays)
            && date <= span.LastSettledOn.AddDays(GraceDays)
        );

    /// <summary>
    /// Whether the date lies between the first span's start and the last one's end, grace included.
    /// Only measured, to show what <see cref="IsCovered"/> leaves out.
    /// </summary>
    public static bool IsWithinHull(
        DateOnly date,
        IReadOnlyCollection<FailToDeliverCusipSpan> earlierSpans
    ) =>
        earlierSpans.Count > 0
        && date >= earlierSpans.Min(span => span.FirstSettledOn).AddDays(-GraceDays)
        && date <= earlierSpans.Max(span => span.LastSettledOn).AddDays(GraceDays);
}
