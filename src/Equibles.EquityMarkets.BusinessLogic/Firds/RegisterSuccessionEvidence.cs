using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Firds;

/// <summary>
/// Whether a register's rows prove that one share line of a market continues another under a new ISIN. The register never
/// says so itself, so the proof is that nothing else fits: the company had one ordinary line on the market, it ended,
/// and its next one opened there the next session, filed alike but for a change between bearer and registered. That
/// change is a reason for a new ISIN which leaves the share as it was; without one the register gives no reason, and a
/// consolidation looks the same there. Anything short of that is no succession.
/// </summary>
public static class RegisterSuccessionEvidence
{
    /// <summary>
    /// The first day the register admits the new line, with the venue code both lines are filed under; null when the
    /// rows prove nothing. <paramref name="rows"/> holds every row of both ISINs, in any register on any venue, and
    /// every equity row the market's register files on its venues for the lines' issuer; rows of other issuers beside
    /// them say nothing about this pair.
    /// </summary>
    public static (DateOnly EffectiveOn, string Venue)? Prove(
        EquityMarket market,
        string replacedIsin,
        string successorIsin,
        IReadOnlyCollection<FirdsInstrumentRecord> rows,
        DateTime now
    )
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(market.TimeZoneId);
        var onMarket = rows.Where(row => market.IsFirdsVenue(row.Mic)).ToList();
        var filed = onMarket.Where(row => row.Authority == market.FirdsAuthority).ToList();
        // The pair's own issuer, as the market's register files either line; another register can file one under a bank.
        var issuers = filed
            .Where(row =>
                row.Lei != null && (row.Isin == replacedIsin || row.Isin == successorIsin)
            )
            .Select(row => row.Lei)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var successor in filed.Where(row => row.Isin == successorIsin))
        {
            var replaced = filed.SingleOrDefault(row =>
                row.Isin == replacedIsin && row.Mic == successor.Mic
            );
            if (
                replaced == null
                || successor.FirstTradeDate == null
                || successor.FirstTradeDate > now
                || !SameShare(replaced, successor)
                || !FiledAlike(replaced)
                || !FiledAlike(successor)
                || LastDay(replaced) is not { } ended
            )
                continue;
            var started = FirstDay(successor, zone).Value;
            if (
                started == NextWeekday(ended)
                && filed.Where(row => row.Isin == replacedIsin).All(row => LastDay(row) <= ended)
                && !filed.Any(row => StandsBeside(row, ended, started))
                && !onMarket.Any(row =>
                    row.Isin == successorIsin && !(FirstDay(row, zone) >= started)
                )
                && !Returns(replaced)
            )
                return (started, successor.Mic);
        }
        return null;

        // No register files the ISIN under another class, on any venue.
        bool FiledAlike(FirdsInstrumentRecord line) =>
            rows.All(row => row.Isin != line.Isin || row.Cfi == null || row.Cfi == line.Cfi);

        // Another equity line of the issuer, whatever its class, that traded on the market when one line gave way to the
        // other: which of them the new ISIN continues is then not proven.
        bool StandsBeside(FirdsInstrumentRecord row, DateOnly ended, DateOnly started) =>
            row.Isin != replacedIsin
            && row.Isin != successorIsin
            && row.Lei != null
            && issuers.Contains(row.Lei)
            && row.Cfi.StartsWith('E')
            && !(FirstDay(row, zone) > started)
            && !(End(row) < ended);

        // A share older than the line it would continue is the company's own coming back from a temporary counter or a
        // tender line, whatever date the register now gives its admission here.
        bool Returns(FirdsInstrumentRecord replaced) =>
            replaced.FirstTradeDate == null
            || rows.Any(row =>
                row.Isin == successorIsin && !(row.FirstTradeDate > replaced.FirstTradeDate)
            );
    }

    // One issuer, one currency and one ordinary class by the first five letters of ISO 10962, with the sixth turning from
    // bearer to registered or back. The third is the voting right: a line filed without one (N) or with none stated (X) is
    // refused, since that is how temporary shares and tender lines are filed, and so is a successor that already has a
    // last day.
    private static bool SameShare(
        FirdsInstrumentRecord replaced,
        FirdsInstrumentRecord successor
    ) =>
        replaced.Lei != null
        && replaced.Lei == successor.Lei
        && replaced.Currency != null
        && replaced.Currency == successor.Currency
        && replaced.Cfi is { Length: 6 } former
        && successor.Cfi is { Length: 6 } current
        && former.StartsWith("ES", StringComparison.Ordinal)
        && former[2] is not ('N' or 'X')
        && former[..5] == current[..5]
        && (former[5], current[5]) is ('B', 'R') or ('R', 'B')
        && successor.TerminationDate == null
        && successor.RemovedAt == null;

    // Registers file a last day as its last second, on the venue's clock or in UTC; both fall on that day in UTC.
    private static DateOnly? LastDay(FirdsInstrumentRecord row) =>
        row.TerminationDate is { } terminated ? DateOnly.FromDateTime(terminated) : null;

    private static DateOnly? End(FirdsInstrumentRecord row) =>
        LastDay(row) ?? (row.RemovedAt is { } removed ? DateOnly.FromDateTime(removed) : null);

    // A first day can be filed as its midnight on the venue's clock, which is the day before in UTC.
    private static DateOnly? FirstDay(FirdsInstrumentRecord row, TimeZoneInfo zone) =>
        row.FirstTradeDate is { } first
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(first, zone))
            : null;

    // No venue holiday is known here, so a succession across one is not proven rather than guessed.
    private static DateOnly NextWeekday(DateOnly day)
    {
        do
        {
            day = day.AddDays(1);
        } while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        return day;
    }
}
