using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Equibles.Core.AutoWiring;
using Equibles.Core.Calendars;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;

namespace Equibles.Finra.HostedService.Services;

[Service(ServiceLifetime.Scoped)]
public sealed class FinraDailyListImportService(
    IFinraClient client,
    FinraDailyListRepository repository,
    IOptions<FinraScraperOptions> options,
    TimeProvider clock,
    ILogger<FinraDailyListImportService> logger
)
{
    private const int PageLimit = 5000;

    public async Task Import(CancellationToken cancellationToken = default)
    {
        if (!options.Value.DailyListEnabled)
            return;

        var scope = OtcDailyListResolver.FullHistoryScope;
        var head = await repository.Read(scope, cancellationToken);
        var prior = head?.Snapshot;
        var previousEntries =
            prior?.Entries.ToDictionary(entry => entry.OtcDailyListId, StringComparer.Ordinal)
            ?? new Dictionary<string, FinraDailyListEntry>(StringComparer.Ordinal);
        var generation = head?.Generation ?? 0;
        var conflict = prior?.State == FinraDailyListState.Disputed;
        var received = new List<FinraDailyListRecord>();
        var pages = new List<PageCapture>();
        var limit = PageLimit;
        var sourceTotal = 0;
        long lastId = 0;
        var requestedAt = clock.GetUtcNow();
        var easternDate = UsMarketCalendar.EasternDate(requestedAt);

        try
        {
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                var offset = received.Count;
                var sentAt = clock.GetUtcNow();
                FinraDailyListPage page;
                try
                {
                    page = await client.GetOtcDailyListPage(offset, limit, cancellationToken);
                }
                catch (HttpRequestException ex)
                    when (ex.StatusCode == HttpStatusCode.RequestEntityTooLarge && limit > 1)
                {
                    limit /= 2;
                    continue;
                }

                ValidatePage(page, offset, limit, offset == 0 ? page.Total : sourceTotal);
                sourceTotal = page.Total;
                foreach (var record in page.Records)
                {
                    var id = long.Parse(record.OtcDailyListId, CultureInfo.InvariantCulture);
                    if (id <= lastId)
                        throw new InvalidDataException(
                            "Source keys are duplicated or out of order."
                        );

                    lastId = id;
                    if (
                        previousEntries.TryGetValue(record.OtcDailyListId, out var previous)
                        && previous.PayloadDigest != record.PayloadDigest
                    )
                        conflict = true;
                }

                received.AddRange(page.Records);
                pages.Add(
                    new PageCapture(
                        offset,
                        limit,
                        page.Total,
                        page.Records.Count,
                        page.SchemaVersion,
                        sentAt,
                        clock.GetUtcNow(),
                        page.ResponseDate,
                        Hash(page.Records.Select(record => record.PayloadDigest).ToArray())
                    )
                );

                // Separate responses can never certify a coherent view without source revision proof.
                // Revoke earlier coverage before waiting on a later page.
                if (
                    conflict
                    || (offset == 0 && received.Count < sourceTotal)
                    || sourceTotal < previousEntries.Count
                )
                    await Invalidate();
                if (page.Records.Any(record => record.PublishedAt > pages[^1].ReceivedAt))
                    throw new InvalidDataException(
                        "A source publication timestamp follows its capture."
                    );
            } while (pages.Count == 0 || received.Count < sourceTotal);

            if (pages.Count != 1)
                throw new InvalidDataException(
                    "Page counts reconcile, but a common source revision could not be established."
                );

            var receivedAt = pages[0].ReceivedAt;
            if (UsMarketCalendar.EasternDate(receivedAt) != easternDate || receivedAt < requestedAt)
                throw new InvalidDataException(
                    "Capture crossed its Eastern date or clock moved backwards."
                );

            var captured = received.ToDictionary(
                record => record.OtcDailyListId,
                StringComparer.Ordinal
            );
            conflict |= previousEntries.Keys.Any(key => !captured.ContainsKey(key));
            if (conflict)
                await Invalidate();

            var through = UsMarketCalendar.PreviousTradingDay(easternDate);
            if (prior?.ThroughDate > through || prior?.RetrievedAt > receivedAt)
                throw new InvalidDataException("Capture predates the preceding snapshot.");

            var digest = Hash(
                new
                {
                    Scope = scope,
                    From = (DateOnly?)null,
                    Through = through,
                    SourceTotal = sourceTotal,
                    Schema = pages[0].Schema,
                    Revision = (string)null,
                    Payloads = received.Select(record => record.PayloadDigest).ToArray(),
                }
            );

            if (
                prior?.Digest == digest
                && head.State == prior.State
                && generation == head.Generation
            )
                return;

            // An incomplete attempt can dispute the head without changing its last complete capture.
            if (prior?.Digest == digest && !conflict)
            {
                await repository.TryRestore(
                    head.ScopeHash,
                    generation,
                    prior,
                    receivedAt,
                    cancellationToken
                );
                return;
            }

            var snapshot = new FinraDailyListSnapshot
            {
                ScopeHash = scope,
                ThroughDate = through,
                RetrievedAt = receivedAt,
                SourceTotal = sourceTotal,
                ReceivedTotal = received.Count,
                Digest = digest,
                State = conflict ? FinraDailyListState.Disputed : FinraDailyListState.Complete,
                SupersedesId = prior?.Id,
                PageManifestJson = JsonSerializer.Serialize(
                    new
                    {
                        OtcDailyListResolver.Dataset,
                        Filters = Array.Empty<string>(),
                        SortFields = new[] { "otcDailyListId" },
                        From = (DateOnly?)null,
                        Through = through,
                        Revision = (string)null,
                        Pages = pages,
                    }
                ),
                Entries = received
                    .Select(record =>
                        Entry(record, previousEntries.GetValueOrDefault(record.OtcDailyListId))
                    )
                    .ToList(),
            };

            var published = await repository.TryPublish(
                generation,
                snapshot,
                conflict ? null : through,
                cancellationToken
            );
            if (!published)
            {
                var latest = await repository.Read(scope, cancellationToken);
                if (
                    latest?.State == FinraDailyListState.Complete
                    && latest.UpdatedAt <= receivedAt
                    && latest.Snapshot.Entries.Any(entry =>
                        !captured.TryGetValue(entry.OtcDailyListId, out var observation)
                        || entry.PayloadDigest != observation.PayloadDigest
                    )
                )
                    await repository.Invalidate(
                        scope,
                        latest.Generation,
                        receivedAt,
                        CancellationToken.None
                    );

                logger.LogInformation(
                    "FINRA Daily List head changed while reconciling; the next cycle will recheck it."
                );
            }
            if (conflict)
                logger.LogWarning(
                    "FINRA Daily List coverage disputed because a previously captured record changed or disappeared."
                );
        }
        catch (Exception ex) when (ex is InvalidDataException or HttpRequestException)
        {
            await Invalidate();
            logger.LogWarning(
                "FINRA Daily List coverage unavailable. {Reason}",
                ex is HttpRequestException transport
                    ? $"Request failed with status {transport.StatusCode}."
                    : ex.Message
            );
        }

        async Task Invalidate()
        {
            // Cancellation after a contrary observation must leave the preceding evidence disputed.
            var evidenceAt = clock.GetUtcNow();
            if (head?.State == FinraDailyListState.Complete && generation == head.Generation)
            {
                if (
                    await repository.Invalidate(
                        scope,
                        generation,
                        evidenceAt,
                        CancellationToken.None
                    ) > 0
                )
                {
                    generation++;
                    return;
                }
            }

            // A capture promoted during this request can also predate the contrary observation.
            // Fence it separately, without publishing this request against a generation it never read.
            var latest = await repository.Read(scope, CancellationToken.None);
            if (latest?.State == FinraDailyListState.Complete && latest.UpdatedAt < evidenceAt)
                await repository.Invalidate(
                    scope,
                    latest.Generation,
                    evidenceAt,
                    cancellationToken
                );
        }
    }

    private static void ValidatePage(
        FinraDailyListPage page,
        int offset,
        int limit,
        int sourceTotal
    )
    {
        if (page.Offset != offset || page.Total != sourceTotal || page.SchemaVersion != "1")
            throw new InvalidDataException("Source offset, total or schema is inconsistent.");

        if (
            page.Records.Count > limit
            || page.Records.Count > page.Total - offset
            || (page.Records.Count == 0 && offset < page.Total)
        )
            throw new InvalidDataException("Source page exceeds its bounds or made no progress.");
    }

    private static string Hash<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static FinraDailyListEntry Entry(
        FinraDailyListRecord record,
        FinraDailyListEntry previous
    ) =>
        new()
        {
            OtcDailyListId = record.OtcDailyListId,
            DividendMasterId = record.DividendMasterId,
            PublishedAt = record.PublishedAt,
            CalendarDay = record.CalendarDay,
            ExDate = record.ExDate,
            EventCode = record.EventCode,
            Reason = record.Reason,
            OldSymbol = record.OldSymbol,
            NewSymbol = record.NewSymbol,
            OldMarket = record.OldMarket,
            NewMarket = record.NewMarket,
            OldClass = record.OldClass,
            NewClass = record.NewClass,
            AddFlag = record.AddFlag,
            DeleteFlag = record.DeleteFlag,
            ChangeSymbolFlag = record.ChangeSymbolFlag,
            ForwardRate = record.ForwardRate,
            ReverseRate = record.ReverseRate,
            OldAdrRate = record.OldAdrRate,
            NewAdrRate = record.NewAdrRate,
            PayloadJson = record.PayloadJson,
            PayloadDigest = record.PayloadDigest,
            SupersedesEntryId =
                previous is not null && previous.PayloadDigest != record.PayloadDigest
                    ? previous.Id
                    : previous?.SupersedesEntryId,
            Disposition = FinraDailyListDisposition.Unresolved,
        };

    private sealed record PageCapture(
        int Offset,
        int Limit,
        int Total,
        int Received,
        string Schema,
        DateTimeOffset SentAt,
        DateTimeOffset ReceivedAt,
        DateTimeOffset? ResponseDate,
        string Digest
    );
}
