using System.Security.Cryptography;
using System.Text;
using Equibles.Core.Calendars;
using Equibles.Finra.BusinessLogic.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;

namespace Equibles.Finra.BusinessLogic;

public sealed class OtcDailyListResolver(FinraDailyListRepository repository, TimeProvider clock)
{
    public const string Dataset = "otcMarket/otcDailyList";
    public static string FullHistoryScope { get; } =
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Dataset}:unfiltered")));

    /// <summary>
    /// Returns candidate observations for each requested exact symbol from one generation.
    /// Coverage describes the capture. Issue continuity and event meaning require their own evidence.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, OtcDailyListEvidence>> Resolve(
        IEnumerable<string> symbols,
        DateOnly requiredThrough,
        CancellationToken cancellationToken = default
    )
    {
        var head = await repository.Read(FullHistoryScope, cancellationToken);
        var snapshot = head?.Snapshot;
        var previousTradingDay = UsMarketCalendar.PreviousTradingDay(
            UsMarketCalendar.EasternDate(clock.GetUtcNow())
        );
        var coverage = head switch
        {
            null => OtcDailyListCoverage.Missing,
            { State: FinraDailyListState.Disputed } => OtcDailyListCoverage.Disputed,
            _ when snapshot == null || snapshot.State != FinraDailyListState.Complete =>
                OtcDailyListCoverage.Disputed,
            _ when head.VerifiedThrough is not { } through
                    || through < previousTradingDay
                    || through < requiredThrough => OtcDailyListCoverage.Stale,
            _ => OtcDailyListCoverage.CompleteCapture,
        };

        var entries = snapshot?.Entries ?? [];
        var byOld = entries.ToLookup(entry => entry.OldSymbol, StringComparer.Ordinal);
        var byNew = entries.ToLookup(entry => entry.NewSymbol, StringComparer.Ordinal);
        var byMaster = entries.ToLookup(entry => entry.DividendMasterId, StringComparer.Ordinal);
        var results = new Dictionary<string, OtcDailyListEvidence>(StringComparer.Ordinal);
        foreach (var symbol in symbols.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = new HashSet<FinraDailyListEntry>();
            var aliases = new Queue<string>();
            var seenSymbols = new HashSet<string>(StringComparer.Ordinal) { symbol };
            var seenMasters = new HashSet<string>(StringComparer.Ordinal);
            aliases.Enqueue(symbol);
            while (aliases.TryDequeue(out var alias))
            {
                foreach (var entry in byOld[alias].Concat(byNew[alias]))
                {
                    if (candidates.Add(entry))
                        AddRelated(entry);
                    if (entry.DividendMasterId is { Length: > 0 } master && seenMasters.Add(master))
                    {
                        foreach (var related in byMaster[master])
                        {
                            if (candidates.Add(related))
                                AddRelated(related);
                        }
                    }
                }
            }

            results.Add(
                symbol,
                new OtcDailyListEvidence(
                    coverage,
                    head?.Generation,
                    snapshot?.Digest,
                    coverage == OtcDailyListCoverage.CompleteCapture ? head.VerifiedThrough : null,
                    candidates
                        .OrderBy(entry => entry.CalendarDay)
                        .ThenBy(entry => entry.PublishedAt)
                        .ThenBy(entry => entry.OtcDailyListId, StringComparer.Ordinal)
                        .ToArray()
                )
            );

            void AddRelated(FinraDailyListEntry entry)
            {
                foreach (var value in new[] { entry.OldSymbol, entry.NewSymbol })
                {
                    if (!string.IsNullOrEmpty(value) && seenSymbols.Add(value))
                        aliases.Enqueue(value);
                }
            }
        }

        return results;
    }
}
