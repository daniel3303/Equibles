using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Equibles.Core.AutoWiring;
using Equibles.Core.Calendars;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Contracts;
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
    ILogger<FinraDailyListImportService> logger,
    IFinraDailyListConnectedSource connectedSource = null
)
{
    private const int PageLimit = 5000;
    private const int ArchivePageLimit = 4;
    private const int AliasLimit = 64;
    private const int RefetchLimit = 4;
    private static readonly DateOnly HistoryFloor = new(2020, 1, 1);
    private static readonly IReadOnlySet<FinraDailyListObservation> NoReconciliations =
        new HashSet<FinraDailyListObservation>();

    public async Task Import(CancellationToken cancellationToken = default)
    {
        if (!options.Value.DailyListEnabled)
            return;

        await ImportArchive(cancellationToken);
        var seeds = options.Value.DailyListConnectedSymbols;
        if (seeds is { Length: > 0 })
            await ImportConnected(
                seeds,
                HistoryFloor,
                UsMarketCalendar.EasternDate(clock.GetUtcNow()),
                cancellationToken
            );
    }

    private async Task ImportArchive(CancellationToken cancellationToken)
    {
        var scope = FinraDailyListScope.Archive;
        await repository.Withhold(scope, clock.GetUtcNow(), onlyCertified: true);
        (long Archive, long Scope)? position = await repository.Position(scope, cancellationToken);
        var received = new List<FinraDailyListRecord>();
        var pages = new List<PageCapture>();
        var limit = PageLimit;
        var sourceTotal = 0;
        long lastId = 0;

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

                ValidatePage(
                    page,
                    offset,
                    limit,
                    offset == 0 ? page.Total : sourceTotal,
                    ref lastId
                );
                sourceTotal = page.Total;
                var capture = CapturePage(page, sentAt, limit);
                position = await repository.Observe(
                    scope,
                    position,
                    Observations(page.Records),
                    [],
                    null,
                    null,
                    NoReconciliations,
                    capture.ReceivedAt
                );
                received.AddRange(page.Records);
                pages.Add(capture);
                cancellationToken.ThrowIfCancellationRequested();
            } while (
                pages.Count < ArchivePageLimit && (pages.Count == 0 || received.Count < sourceTotal)
            );

            await Publish(
                scope,
                position,
                [],
                received,
                pages,
                null,
                null,
                null,
                NoReconciliations,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (received.Count > 0)
        {
            await repository.Observe(
                scope,
                null,
                Observations(received),
                [],
                null,
                null,
                NoReconciliations,
                clock.GetUtcNow()
            );
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or HttpRequestException)
        {
            ReportUnavailable(ex);
        }
    }

    public async Task ImportConnected(
        IEnumerable<string> seeds,
        DateOnly requiredFrom,
        DateOnly requiredThrough,
        CancellationToken cancellationToken = default
    )
    {
        if (!options.Value.DailyListEnabled)
            return;

        ArgumentOutOfRangeException.ThrowIfGreaterThan(requiredFrom, requiredThrough);
        foreach (var seed in seeds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(seed))
            {
                logger.LogWarning(
                    "FINRA Daily List connected capture requires a nonblank exact symbol."
                );
                continue;
            }

            var scope = FinraDailyListScope.Connected(seed);
            try
            {
                if (connectedSource == null)
                    throw new InvalidDataException(
                        "A source capability for one atomic old/new symbol union is unavailable."
                    );

                await CaptureConnected(
                    scope,
                    seed,
                    requiredFrom,
                    requiredThrough,
                    cancellationToken
                );
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException)
            {
                await repository.Withhold(scope, clock.GetUtcNow());
                ReportUnavailable(ex);
            }
        }
    }

    private async Task CaptureConnected(
        string scope,
        string seed,
        DateOnly requiredFrom,
        DateOnly requiredThrough,
        CancellationToken cancellationToken
    )
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal) { seed };
        var baseline = await repository.Read(scope, cancellationToken);
        // Keep former aliases in the required query even after a source row disappears.
        if (baseline?.Snapshot is { } prior)
        {
            aliases.UnionWith(FinraDailyListScope.ReadConnectedAliases(prior.PageManifestJson));

            aliases.UnionWith(
                Aliases(
                    prior.Entries.SelectMany(entry => new[] { entry.OldSymbol, entry.NewSymbol })
                )
            );
        }
        aliases.UnionWith(
            Aliases(
                FinraDailyListRepository
                    .Pending(baseline)
                    .Where(observation => observation.Witness != null)
                    .SelectMany(observation =>
                        new[] { observation.Witness.OldSymbol, observation.Witness.NewSymbol }
                    )
            )
        );
        (long Archive, long Scope)? position = await repository.Position(scope, cancellationToken);
        if ((baseline?.Generation ?? 0) != position.Value.Scope)
            return;

        for (var attempt = 0; attempt < RefetchLimit && aliases.Count <= AliasLimit; attempt++)
        {
            var requested = aliases.Order(StringComparer.Ordinal).ToArray();
            var sentAt = clock.GetUtcNow();
            var capture = await connectedSource.Read(
                requested,
                requiredFrom,
                requiredThrough,
                PageLimit,
                cancellationToken
            );
            if (capture?.Page is not { } page)
                throw new InvalidDataException("The source did not attest a combined response.");

            long lastId = 0;
            ValidatePage(page, 0, PageLimit, page.Total, ref lastId);
            if (
                page.Records.Any(row =>
                    !aliases.Contains(row.OldSymbol) && !aliases.Contains(row.NewSymbol)
                )
            )
                throw new InvalidDataException(
                    "A connected response contains a row outside its requested symbol union."
                );

            var receipt = CapturePage(page, sentAt, PageLimit);
            aliases.UnionWith(
                Aliases(page.Records.SelectMany(row => new[] { row.OldSymbol, row.NewSymbol }))
            );
            var complete =
                page.Records.Count == page.Total
                && capture.From <= requiredFrom
                && capture.Through >= requiredThrough
                && capture.From <= capture.Through;
            var closed = complete && aliases.Count == requested.Length;
            IReadOnlySet<FinraDailyListObservation> reconciled =
                closed && capture.Reconciled != null
                    ? capture.Reconciled.ToHashSet()
                    : NoReconciliations;
            position = await repository.Observe(
                scope,
                position,
                Observations(page.Records),
                closed ? requested : [],
                closed ? capture.From : null,
                closed ? capture.Through : null,
                reconciled,
                receipt.ReceivedAt,
                retainForClosure: !closed || cancellationToken.IsCancellationRequested
            );

            if (!complete)
                throw new InvalidDataException(
                    "The combined response does not reconcile to the total and required history bounds."
                );

            if (position == null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }

            if (closed)
            {
                await Publish(
                    scope,
                    position,
                    requested,
                    page.Records,
                    [receipt],
                    capture.From,
                    capture.Through,
                    capture.SourceRevision,
                    reconciled,
                    cancellationToken
                );
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        throw new InvalidDataException(
            "The connected symbol set did not close within the capture bounds."
        );
    }

    private async Task Publish(
        string scope,
        (long Archive, long Scope)? position,
        string[] aliases,
        IReadOnlyList<FinraDailyListRecord> records,
        IReadOnlyList<PageCapture> pages,
        DateOnly? from,
        DateOnly? through,
        string revision,
        IReadOnlySet<FinraDailyListObservation> reconciled,
        CancellationToken cancellationToken
    )
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (position is not { } expected)
                return;

            if (await Commit(expected))
                return;
        }
        catch (OperationCanceledException)
        {
            await Recheck(retainForClosure: scope != FinraDailyListScope.Archive);
            throw;
        }

        await Recheck();
        logger.LogInformation(
            "FINRA Daily List head changed while reconciling; the next cycle will recheck it."
        );

        Task<(long, long)?> Recheck(bool retainForClosure = false) =>
            repository.Observe(
                scope,
                position,
                Observations(records),
                aliases,
                from,
                through,
                reconciled,
                pages[^1].ReceivedAt,
                retainForClosure
            );

        async Task<bool> Commit((long Archive, long Scope) expected)
        {
            var prior = (await repository.Read(scope, cancellationToken))?.Snapshot;
            var previous = prior?.Entries.ToDictionary(
                entry => entry.OtcDailyListId,
                StringComparer.Ordinal
            );
            var reconciliations = reconciled
                .OrderBy(item => item.SourceId, StringComparer.Ordinal)
                .ThenBy(item => item.PayloadDigest, StringComparer.Ordinal)
                .ToArray();
            var archiveReconciliations = FinraDailyListScope
                .ReadArchiveReconciliations(prior?.PageManifestJson)
                .Concat(reconciliations)
                .Select(observation => observation.Key())
                .Distinct()
                .OrderBy(observation => observation.SourceId, StringComparer.Ordinal)
                .ThenBy(observation => observation.PayloadDigest, StringComparer.Ordinal)
                .ToArray();
            var filter = new
            {
                FinraDailyListScope.Dataset,
                Aliases = aliases,
                SortFields = new[] { FinraDailyListRecord.KeyField },
                From = from,
                Through = through,
                Revision = revision,
                SourceTotal = pages[0].Total,
                Schema = pages[0].Schema,
                Reconciliations = reconciliations,
                ArchiveReconciliations = archiveReconciliations,
            };
            var snapshot = new FinraDailyListSnapshot
            {
                ScopeHash = scope,
                FromDate = from,
                ThroughDate = through,
                Revision = revision,
                RetrievedAt = pages[^1].ReceivedAt,
                SourceTotal = filter.SourceTotal,
                ReceivedTotal = records.Count,
                Digest = Hash(
                    new
                    {
                        Scope = scope,
                        Filter = filter,
                        Payloads = records.Select(row => row.PayloadDigest),
                    }
                ),
                State = through.HasValue
                    ? FinraDailyListState.Complete
                    : FinraDailyListState.Unverified,
                SupersedesId = prior?.Id,
                PageManifestJson = JsonSerializer.Serialize(new { Filter = filter, Pages = pages }),
                Entries = records
                    .Select(row => Entry(row, previous?.GetValueOrDefault(row.OtcDailyListId)))
                    .ToList(),
            };

            return await repository.TryPublish(expected, snapshot, reconciled, cancellationToken);
        }
    }

    private void ReportUnavailable(Exception ex) =>
        logger.LogWarning(
            "FINRA Daily List evidence unavailable. {Reason}",
            ex is HttpRequestException transport
                ? $"Request failed with status {transport.StatusCode}."
                : ex.Message
        );

    private PageCapture CapturePage(FinraDailyListPage page, DateTimeOffset sentAt, int limit) =>
        new(
            page.Offset,
            limit,
            page.Total,
            page.Records.Count,
            page.SchemaVersion,
            sentAt,
            clock.GetUtcNow(),
            page.ResponseDate,
            Hash(page.Records.Select(record => record.PayloadDigest).ToArray())
        );

    private static IEnumerable<string> Aliases(IEnumerable<string> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value));

    private static Dictionary<string, FinraDailyListObservedRow> Observations(
        IReadOnlyList<FinraDailyListRecord> records
    ) =>
        records.ToDictionary(
            row => row.OtcDailyListId,
            row => new FinraDailyListObservedRow(
                row.OtcDailyListId,
                row.PayloadDigest,
                row.CalendarDay,
                row.OldSymbol,
                row.NewSymbol
            ),
            StringComparer.Ordinal
        );

    private static void ValidatePage(
        FinraDailyListPage page,
        int offset,
        int limit,
        int sourceTotal,
        ref long lastId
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

        foreach (var record in page.Records)
        {
            if (
                !long.TryParse(
                    record.OtcDailyListId,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var id
                )
                || id <= lastId
            )
                throw new InvalidDataException(
                    "Source keys are invalid, duplicated or out of order."
                );

            lastId = id;
        }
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
            DailyListDatetime = record.DailyListDatetime,
            ExDateText = record.ExDateText,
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
