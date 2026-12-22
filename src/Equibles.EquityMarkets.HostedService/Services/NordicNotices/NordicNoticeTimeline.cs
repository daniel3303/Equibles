using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// Orders what a market's notices state since its last good list, so each board of a share follows one notice at a time.
public static class NordicNoticeTimeline
{
    // The claims that stand: the newest notice of each arrival and departure, those the last good list already governs
    // left out. The list is judged after the newest notice is chosen, so a postponed event never returns on its old day.
    public static List<NordicNoticeClaim> Standing(
        EquityMarket market,
        NasdaqNordicMarket nasdaq,
        IReadOnlyCollection<NordicStoredNotice> notices,
        DateTime refreshedAt
    ) =>
        notices
            .Where(notice =>
                notice.Event.Kind != NasdaqNordicNoticeKind.Unrecognised
                && notice.Event.Market == nasdaq
            )
            .SelectMany(notice => Claims(market, notice))
            .GroupBy(claim => (claim.Isin, claim.Board, claim.Arrives))
            .Select(claims =>
                claims
                    .OrderByDescending(claim => claim.Notice.PublishedAt)
                    .ThenBy(claim => claim.Notice.Address.ToString(), StringComparer.Ordinal)
                    .First()
            )
            .Where(claim => claim.EffectiveAt > refreshedAt)
            .Select(claim => claim with { Held = HeldBy(claim.Notice, notices) })
            .ToList();

    // The one claim each board of a share follows now: the latest to have taken effect, so a share that came and left
    // again is not brought back.
    public static List<NordicNoticeClaim> Due(
        IReadOnlyCollection<NordicNoticeClaim> standing,
        DateTime now
    ) =>
        standing
            .Where(claim => claim.EffectiveAt <= now)
            .GroupBy(claim => (claim.Isin, claim.Board))
            .Select(claims =>
                claims
                    .OrderByDescending(claim => claim.EffectiveAt)
                    .ThenByDescending(claim => claim.Notice.PublishedAt)
                    .ThenBy(claim => claim.Notice.Address.ToString(), StringComparer.Ordinal)
                    .First()
            )
            // Arrivals first: a move's old line leaves only once its new one stands.
            .OrderByDescending(claim => claim.Arrives)
            .ThenBy(claim => claim.EffectiveAt)
            .ThenBy(claim => claim.Isin, StringComparer.Ordinal)
            .ToList();

    // The start of a day on the market's own clock, in UTC.
    public static DateTime Midnight(EquityMarket market, DateOnly day) =>
        TimeZoneInfo.ConvertTimeToUtc(
            day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified),
            TimeZoneInfo.FindSystemTimeZoneById(market.TimeZoneId)
        );

    private static IEnumerable<NordicNoticeClaim> Claims(
        EquityMarket market,
        NordicStoredNotice notice
    )
    {
        var stated = notice.Event;
        if (stated.ToBoard is { } joined && stated.FirstTradingDay is { } first)
            yield return new NordicNoticeClaim(notice, joined, true, Midnight(market, first));
        if (stated.FromBoard is { } left && stated.LastTradingDay is { } last)
            yield return new NordicNoticeClaim(
                notice,
                left,
                false,
                Midnight(market, last.AddDays(1))
            );
    }

    // The same notice in another language is not a later one.
    private static string HeldBy(
        NordicStoredNotice notice,
        IReadOnlyCollection<NordicStoredNotice> notices
    )
    {
        var later = notices
            .Where(other =>
                other.Event.Kind == NasdaqNordicNoticeKind.Unrecognised
                && other.Address.Id != notice.Address.Id
                && other.PublishedAt > notice.PublishedAt
                && other.Event.StatedIsins.Contains(notice.Event.Isin)
            )
            .MaxBy(other => other.PublishedAt);
        return later == null
            ? null
            : $"the later notice {later.Address} was not understood: {later.Event.Reason}";
    }
}
