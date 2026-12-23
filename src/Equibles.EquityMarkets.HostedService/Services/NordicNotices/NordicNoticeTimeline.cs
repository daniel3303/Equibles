using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// Orders what a market's notices state since its last good list, so each board of a share follows one notice at a time.
public static class NordicNoticeTimeline
{
    // The claims that stand: the newest notice of each step, those the last good list already governs left out. The list
    // is judged after the newest notice is chosen, so a postponed event never returns on its old day.
    public static List<NordicNoticeClaim> Standing(
        EquityMarket market,
        NasdaqNordicMarket nasdaq,
        IReadOnlyCollection<NordicStoredNotice> notices,
        DateTime refreshedAt
    ) =>
        notices
            .Where(notice => notice.Event.Market == nasdaq)
            .SelectMany(notice => Claims(market, notice))
            // A change of ISIN is known by the ISIN it ends: its correction can state another new one.
            .GroupBy(claim => (claim.Event.FormerIsin ?? claim.Isin, claim.Board, claim.Step))
            .Select(claims =>
                claims
                    .OrderByDescending(claim => claim.Notice.PublishedAt)
                    .ThenBy(claim => claim.Notice.Address.ToString(), StringComparer.Ordinal)
                    .First()
            )
            .Where(claim => claim.EffectiveAt > refreshedAt)
            .Select(claim => claim with { Held = HeldBy(claim.Notice, notices) })
            .ToList();

    // The claims to follow now: of those that put a share on a board or take it off, only the latest to have taken effect,
    // so a share that came and left again is not brought back, nor one that trades on under another ISIN.
    public static List<NordicNoticeClaim> Due(
        IReadOnlyCollection<NordicNoticeClaim> standing,
        DateTime now
    )
    {
        var effective = standing.Where(claim => claim.EffectiveAt <= now).ToList();
        var placing = effective
            .Where(claim => claim.Step != NordicNoticeStep.SymbolChange)
            .OrderByDescending(claim => claim.EffectiveAt)
            .ThenByDescending(claim => claim.Notice.PublishedAt)
            .ThenBy(claim => claim.Notice.Address.ToString(), StringComparer.Ordinal)
            .ToList();
        return placing
            .Where((claim, order) => !placing.Take(order).Any(claim.Concerns))
            .Concat(effective.Where(claim => claim.Step == NordicNoticeStep.SymbolChange))
            // Departures last: a move's old line leaves only once its new one stands.
            .OrderBy(claim => claim.Step)
            .ThenBy(claim => claim.EffectiveAt)
            .ThenBy(claim => claim.Isin, StringComparer.Ordinal)
            .ToList();
    }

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
        {
            var step = stated.Kind switch
            {
                NasdaqNordicNoticeKind.SymbolChange => NordicNoticeStep.SymbolChange,
                NasdaqNordicNoticeKind.IsinChange => NordicNoticeStep.IsinChange,
                _ => NordicNoticeStep.Arrival,
            };
            yield return new NordicNoticeClaim(notice, joined, step, Starts(market, notice, first));
        }
        if (stated.FromBoard is { } left && stated.LastTradingDay is { } last)
            yield return new NordicNoticeClaim(
                notice,
                left,
                NordicNoticeStep.Departure,
                Midnight(market, last.AddDays(1))
            );
    }

    // A change of symbol announced for a day already trading holds from the next one: the session goes on under the old
    // symbol, and the correction that follows such a notice comes in time.
    private static DateTime Starts(EquityMarket market, NordicStoredNotice notice, DateOnly day)
    {
        if (notice.Event.Kind != NasdaqNordicNoticeKind.SymbolChange)
            return Midnight(market, day);
        while (Midnight(market, day) < notice.PublishedAt)
        {
            day = day.AddDays(1);
        }
        return Midnight(market, day);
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
                && other.DisclosureId != notice.DisclosureId
                && other.PublishedAt > notice.PublishedAt
                && (
                    other.Event.StatedIsins.Contains(notice.Event.Isin)
                    || other.Event.StatedIsins.Contains(notice.Event.FormerIsin)
                )
            )
            .MaxBy(other => other.PublishedAt);
        return later == null
            ? null
            : $"the later notice {later.Address} was not understood: {later.Event.Reason}";
    }
}
