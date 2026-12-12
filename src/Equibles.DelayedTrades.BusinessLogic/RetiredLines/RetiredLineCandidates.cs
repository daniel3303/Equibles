using Equibles.Core.Identity;
using Equibles.Integrations.Esma.Models;

namespace Equibles.DelayedTrades.BusinessLogic.RetiredLines;

// Which of the register's terminated records name a retired line of a market's venue: the record of the venue itself,
// with a valid LEI, terminated on or after the market's floor and before the market's local day (a termination still
// ahead is no delisting yet). An ISIN the register records twice for the venue is refused rather than guessed.
public static class RetiredLineCandidates
{
    public static List<TerminatedLineRecord> Select(
        IEnumerable<TerminatedLineRecord> records,
        string venue,
        DateOnly since,
        DateOnly localToday,
        out int ambiguous
    )
    {
        var groups = records
            .Where(record => record.Mic == venue)
            .GroupBy(record => record.Isin, StringComparer.Ordinal)
            .ToList();
        ambiguous = groups.Count(group => group.Count() > 1);
        return groups
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .Where(record => InternationalSecurityIdentifiers.IsValidLei(record.Lei))
            .Where(record => TerminatedOn(record) >= since && TerminatedOn(record) < localToday)
            .OrderBy(record => record.TerminatedAt)
            .ThenBy(record => record.Isin, StringComparer.Ordinal)
            .ToList();
    }

    // The register states the end of the line's last day in UTC (23:59:59Z), so its UTC date is that day.
    public static DateOnly TerminatedOn(TerminatedLineRecord record) =>
        DateOnly.FromDateTime(record.TerminatedAt);
}
