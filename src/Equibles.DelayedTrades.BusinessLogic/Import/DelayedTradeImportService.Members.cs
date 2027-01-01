using Equibles.DelayedTrades.BusinessLogic.Prints;
using Equibles.DelayedTrades.BusinessLogic.Sessions;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

public partial class DelayedTradeImportService
{
    // A fetch's files as one read takes them. The first file is the session and fails the read when it fails. Each
    // companion is parsed once on its own first, so one that cannot be read, that holds another session, or that the
    // venue answers missing after serving it for this session leaves the session partial: the lines only it prints
    // keep what they hold until it reads, and every other line is read as usual.
    private sealed class SessionMembers
    {
        private readonly DateOnly?[] _heldSessions;
        private readonly bool[] _uncovered;

        private SessionMembers(DelayedTradeFile file, DateOnly?[] heldSessions)
        {
            File = file;
            _heldSessions = heldSessions;
            _uncovered = new bool[file.Companions.Count];
        }

        // The fetch, each companion that could not be read carried unread, so nothing is parsed from it.
        public DelayedTradeFile File { get; private set; }

        public bool IsWhole => !_uncovered.Contains(true);

        // Whether every file was served and holds the session: only then does a line none of them prints stand for a line
        // that did not trade. A missing file reads as a window without trades for the session, but proves no absence.
        public bool ProvesAbsence(DateOnly sessionDate) =>
            IsWhole
            && File.Companions.Select(
                    (companion, index) =>
                        companion.Outcome == DelayedTradeFetchOutcome.Served
                        && _heldSessions[index] == sessionDate
                )
                .All(holds => holds);

        public int UncoveredCount => _uncovered.Count(uncovered => uncovered);

        public IReadOnlyList<DelayedTradeUnreadFile> Unread =>
            File
                .Companions.Where((_, index) => _uncovered[index])
                .Select(companion => new DelayedTradeUnreadFile(
                    companion.SourceUrl,
                    companion.Failure
                ))
                .ToList();

        // The files whose readings a read of the session may withdraw: the ones that hold it.
        public IReadOnlySet<string> Covering =>
            File
                .Companions.Where((_, index) => !_uncovered[index])
                .Select(companion => companion.SourceUrl)
                .Append(File.SourceUrl)
                .ToHashSet(StringComparer.Ordinal);

        public static SessionMembers Read(
            IDelayedTradeSource source,
            DelayedTradeFile file,
            TimeZoneInfo zone
        )
        {
            if (file.Companions.Count == 0)
                return new SessionMembers(file, []);
            var held = new DateOnly?[file.Companions.Count];
            var companions = new List<DelayedTradeFile>(file.Companions.Count);
            for (var index = 0; index < file.Companions.Count; index++)
            {
                var companion = file.Companions[index];
                if (companion.Outcome == DelayedTradeFetchOutcome.Served)
                {
                    try
                    {
                        held[index] = HeldSession(
                            source.Parse(companion, new DelayedTradeParseCounters()),
                            zone
                        );
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        companion = companion.AsUnread(exception);
                    }
                }
                companions.Add(companion);
            }
            return new SessionMembers(file with { Companions = companions }, held);
        }

        // Settles which companions hold the session the first file names. Euronext answers an empty file as missing,
        // so a missing answer is a window in which nothing traded, unless the venue served that file with prints of
        // this very session before: then it is a failed read, and the lines it printed keep their session.
        public async Task Resolve(
            DateOnly? sessionDate,
            Func<DelayedTradeFile, DateOnly, Task<bool>> servedForSession
        )
        {
            var companions = File.Companions.ToList();
            for (var index = 0; index < companions.Count; index++)
            {
                var companion = companions[index];
                if (
                    companion.Outcome == DelayedTradeFetchOutcome.NoSession
                    && sessionDate != null
                    && await servedForSession(companion, sessionDate.Value)
                )
                {
                    companion = companion.AsUnread(
                        new InvalidDataException(
                            $"{companion.SourceUrl} answered missing after it was served for the session of {sessionDate:yyyy-MM-dd}."
                        )
                    );
                    companions[index] = companion;
                }
                // A served file still holding another session (the venue flips its files at different moments)
                // prints nothing of this one, so it is not read for it.
                _uncovered[index] =
                    companion.Outcome == DelayedTradeFetchOutcome.Unreadable
                    || (
                        companion.Outcome == DelayedTradeFetchOutcome.Served
                        && sessionDate != null
                        && _heldSessions[index] != null
                        && _heldSessions[index] != sessionDate
                    );
            }
            if (companions.Count > 0)
                File = File with { Companions = companions };
        }

        // The session each member's capture records: the first file's is the session read; a read companion's is the
        // one its own prints hold; an unread one's is the session it was not read for.
        public IReadOnlyList<DateOnly?> CaptureSessions(DateOnly? sessionDate) =>
            File
                .Companions.Select(
                    (companion, index) =>
                        companion.Outcome switch
                        {
                            DelayedTradeFetchOutcome.Served => _heldSessions[index],
                            DelayedTradeFetchOutcome.Unreadable => sessionDate,
                            _ => null,
                        }
                )
                .Prepend(sessionDate)
                .ToList();

        // The session most of a file's counted prints were traded on, the later one on a tie; null when it counts none.
        private static DateOnly? HeldSession(
            IEnumerable<DelayedTradePrint> prints,
            TimeZoneInfo zone
        )
        {
            var days = new Dictionary<DateOnly, int>();
            foreach (var print in prints.Where(DelayedTradePrintFilter.IsCounted))
            {
                var day = DelayedTradeSessionAggregator.SessionDate(print.TradedAtUtc, zone);
                days[day] = days.GetValueOrDefault(day) + 1;
            }
            return days.Count == 0
                ? null
                : days.OrderByDescending(day => day.Value)
                    .ThenByDescending(day => day.Key)
                    .First()
                    .Key;
        }
    }

    private async Task<bool> ServedForSession(
        EquityMarket market,
        DelayedTradeFile file,
        DateOnly sessionDate,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>()
            .HasServedFileOfSession(
                market.Code,
                file.SourceUrl,
                file.Window,
                sessionDate,
                cancellationToken
            );
    }
}
