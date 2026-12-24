using Equibles.Core.Calendars;
using Equibles.Finra.BusinessLogic.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;

namespace Equibles.Finra.BusinessLogic;

public sealed class OtcDailyListResolver(FinraDailyListRepository repository, TimeProvider clock)
{
    /// <summary>Returns exact-symbol observations and separately attested interval coverage.</summary>
    public async Task<IReadOnlyDictionary<string, OtcDailyListEvidence>> Resolve(
        IEnumerable<string> symbols,
        DateOnly requiredFrom,
        DateOnly requiredThrough,
        CancellationToken cancellationToken = default
    )
    {
        var requested = symbols.Distinct(StringComparer.Ordinal).ToArray();
        var heads = (
            await repository.Read(
                [FinraDailyListScope.Archive, .. requested.Select(FinraDailyListScope.Connected)],
                cancellationToken
            )
        ).ToDictionary(head => head.ScopeHash, StringComparer.Ordinal);
        var archive = heads.GetValueOrDefault(FinraDailyListScope.Archive);
        var previousTradingDay = UsMarketCalendar.PreviousTradingDay(
            UsMarketCalendar.EasternDate(clock.GetUtcNow())
        );
        CandidateIndex archiveIndex = null;
        var results = new Dictionary<string, OtcDailyListEvidence>(StringComparer.Ordinal);
        foreach (var symbol in requested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var head = heads.GetValueOrDefault(FinraDailyListScope.Connected(symbol));
            var snapshot = head?.Snapshot;
            var coverage = head switch
            {
                null => archive?.Snapshot == null
                    ? OtcDailyListCoverage.Missing
                    : OtcDailyListCoverage.Unverified,
                { State: FinraDailyListState.Disputed } => OtcDailyListCoverage.Disputed,
                _ when snapshot?.State != FinraDailyListState.Complete =>
                    OtcDailyListCoverage.Unverified,
                _ when snapshot.FromDate is not { } from
                        || from > requiredFrom
                        || head?.VerifiedThrough is not { } through
                        || through < previousTradingDay
                        || through < requiredThrough => OtcDailyListCoverage.Stale,
                _ => OtcDailyListCoverage.CompleteCapture,
            };
            var index =
                snapshot != null
                    ? new CandidateIndex(snapshot.Entries)
                    : archiveIndex ??= new CandidateIndex(archive?.Snapshot?.Entries ?? []);
            results.Add(
                symbol,
                new OtcDailyListEvidence(
                    coverage,
                    (head ?? archive)?.Generation,
                    (snapshot ?? archive?.Snapshot)?.Digest,
                    coverage == OtcDailyListCoverage.CompleteCapture ? head?.VerifiedThrough : null,
                    index.Find(symbol),
                    FinraDailyListRepository
                        .Pending(head)
                        .OrderBy(item => item.SourceId, StringComparer.Ordinal)
                        .ThenBy(item => item.PayloadDigest, StringComparer.Ordinal)
                        .ToArray()
                )
            );
        }

        return results;
    }

    private sealed class CandidateIndex(IEnumerable<FinraDailyListEntry> entries)
    {
        private readonly ILookup<string, FinraDailyListEntry> _byOld = entries.ToLookup(
            entry => entry.OldSymbol,
            StringComparer.Ordinal
        );
        private readonly ILookup<string, FinraDailyListEntry> _byNew = entries.ToLookup(
            entry => entry.NewSymbol,
            StringComparer.Ordinal
        );
        private readonly ILookup<string, FinraDailyListEntry> _byMaster = entries.ToLookup(
            entry => entry.DividendMasterId,
            StringComparer.Ordinal
        );

        public IReadOnlyList<FinraDailyListEntry> Find(string symbol)
        {
            var candidates = new HashSet<FinraDailyListEntry>();
            var aliases = new Queue<string>();
            var seenSymbols = new HashSet<string>(StringComparer.Ordinal) { symbol };
            var seenMasters = new HashSet<string>(StringComparer.Ordinal);
            aliases.Enqueue(symbol);
            while (aliases.TryDequeue(out var alias))
            {
                foreach (var entry in _byOld[alias].Concat(_byNew[alias]))
                {
                    if (candidates.Add(entry))
                        AddRelated(entry);
                    if (
                        entry.DividendMasterId is { } master
                        && long.TryParse(
                            master,
                            System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var key
                        )
                        && key > 0
                        && seenMasters.Add(master)
                    )
                    {
                        foreach (var related in _byMaster[master])
                        {
                            if (candidates.Add(related))
                                AddRelated(related);
                        }
                    }
                }
            }

            return candidates
                .OrderBy(entry => entry.CalendarDay)
                .ThenBy(entry => entry.PublishedAt)
                .ThenBy(entry => entry.OtcDailyListId, StringComparer.Ordinal)
                .ToArray();

            void AddRelated(FinraDailyListEntry entry)
            {
                foreach (
                    var value in new[] { entry.OldSymbol, entry.NewSymbol }.Where(value =>
                        !string.IsNullOrEmpty(value) && seenSymbols.Add(value)
                    )
                )
                    aliases.Enqueue(value);
            }
        }
    }
}
