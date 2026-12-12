using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.Core.Identity;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Esma.Models;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gleif.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.DelayedTrades.BusinessLogic.RetiredLines;

// Stores the lines a market's register records as terminated since the market's floor as withdrawn listings with their
// daily history, so a market's past includes the companies that left it. The register (FIRDS, read once a local day)
// names each line by ISIN and states its issuer's LEI and its termination; the venue's session table of the line's last
// days states its short name, the only symbol the venue keeps for a line it no longer lists, and its currency; the venue's
// archive of that name holds its every session. GLEIF confirms the LEI record before the issuer is created or joined.
//
// A line is read once: its marker (DelayedTradeDataset.RetiredLineHistory) is written when it is stored or refused for
// good, so a rerun requests nothing. A page that cannot be read (a failed request, or a page that reads wrong and is
// refused whole) ends the pass and leaves the line due, waiting for the market's next local day so the lines after it
// are still read. A share the venue still lists is never read. A line is identity first, then history, each
// idempotent, so a pass stopped between them completes the line next time.
[Service]
public class RetiredLineService(
    IServiceScopeFactory scopeFactory,
    IEnumerable<ITerminatedLineRegister> registers,
    GleifIdentityClient gleifClient,
    EquityDirectoryIdentityImporter identityImporter,
    DelayedTradeBarWriter barWriter,
    RetiredLineRegisterState registerState,
    IOptions<DelayedTradeScraperOptions> options,
    ILogger<RetiredLineService> logger
)
{
    // The source every identity this lane writes is recorded under, keyed by the issuer's LEI.
    public const string IdentitySource = "firds-terminated-lines";

    public async Task<RetiredLinePass> Run(
        EquityMarket market,
        ISessionResultsSource sessions,
        IInstrumentHistorySource history,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        var settings = options.Value;
        if (market.RetiredLinesSince is not { } since || settings.RetiredLinesPerPass <= 0)
            return RetiredLinePass.Idle;
        // The venue's archive names no venue code, so it can only be read for a market priced on one line.
        var venues = market.RegularLineCodes.ToList();
        var register = registers.FirstOrDefault(candidate =>
            candidate.Authority == market.FirdsAuthority
        );
        if (venues.Count != 1 || register == null)
        {
            logger.LogWarning(
                "{Market} names retired-line source {Source} but is priced on {Count} venue codes or has no register of {Authority}; nothing is read",
                market.Code,
                history.SourceKey,
                venues.Count,
                market.FirdsAuthority
            );
            return new RetiredLinePass(0, 0, 0, "no single venue code or no register");
        }
        var venue = venues[0];
        var localToday = DelayedTradeClock.LocalDate(utcNow, DelayedTradeClock.Zone(market));
        var records = registerState.ReadOn(market.Code, localToday);
        if (records == null)
        {
            try
            {
                records = await register.ListTerminatedShares([venue], since, cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            {
                logger.LogWarning(
                    exception,
                    "{Market} register of terminated lines unreadable; the pass waits for the next one",
                    market.Code
                );
                return new RetiredLinePass(0, 0, 0, $"register unreadable: {exception.Message}");
            }
            registerState.Record(market.Code, localToday, records);
        }
        var candidates = RetiredLineCandidates.Select(
            records,
            venue,
            since,
            localToday,
            out var ambiguous
        );
        if (ambiguous > 0)
            logger.LogWarning(
                "{Market} register records {Ambiguous} ISINs twice on {Venue}; they are not read",
                market.Code,
                ambiguous,
                venue
            );
        var due = await Due(
            market,
            venue,
            candidates,
            registerState.Waiting(market.Code, localToday),
            settings.RetiredLinesPerPass,
            cancellationToken
        );
        if (due.Count == 0)
            return RetiredLinePass.Idle;

        var pass = new PassState(settings, cancellationToken);
        int stored = 0,
            refused = 0;
        foreach (var record in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await ReadLine(
                market,
                venue,
                sessions,
                history,
                record,
                localToday,
                pass,
                cancellationToken
            );
            if (outcome.Error != null)
            {
                registerState.Wait(market.Code, localToday, record.Isin);
                return new RetiredLinePass(pass.Requested, stored, refused, outcome.Error);
            }
            await Mark(outcome.Marker, cancellationToken);
            if (outcome.Marker.MatchedCount > 0)
                stored++;
            else
                refused++;
        }
        return new RetiredLinePass(pass.Requested, stored, refused, null);
    }

    // The candidates no marker covers, whose share the venue does not list today and whose pages did not fail today, at
    // most a pass's worth.
    private async Task<List<TerminatedLineRecord>> Due(
        EquityMarket market,
        string venue,
        IReadOnlyCollection<TerminatedLineRecord> candidates,
        IReadOnlySet<string> waiting,
        int room,
        CancellationToken cancellationToken
    )
    {
        if (candidates.Count == 0)
            return [];
        var prefix = DelayedTradeDataset.RetiredLineScope(market.Code, "");
        var isins = candidates.Select(record => record.Isin).ToList();
        using var scope = scopeFactory.CreateScope();
        var marked = (
            await scope
                .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                .GetAll()
                .Where(row =>
                    row.Dataset == DelayedTradeDataset.RetiredLineHistory
                    && row.ScopeKey.StartsWith(prefix)
                )
                .Select(row => row.ScopeKey)
                .ToListAsync(cancellationToken)
        ).ToHashSet(StringComparer.Ordinal);
        var listed = (
            await scope
                .ServiceProvider.GetRequiredService<EquityListingRepository>()
                .GetAll()
                .Where(listing =>
                    listing.Active
                    && listing.MarketIdentifierCode == venue
                    && isins.Contains(listing.Security.Isin)
                )
                .Select(listing => listing.Security.Isin)
                .ToListAsync(cancellationToken)
        ).ToHashSet(StringComparer.Ordinal);
        return candidates
            .Where(record =>
                !marked.Contains(DelayedTradeDataset.RetiredLineScope(market.Code, record.Isin))
            )
            .Where(record => !listed.Contains(record.Isin) && !waiting.Contains(record.Isin))
            .Take(room)
            .ToList();
    }

    private async Task<LineOutcome> ReadLine(
        EquityMarket market,
        string venue,
        ISessionResultsSource sessions,
        IInstrumentHistorySource history,
        TerminatedLineRecord record,
        DateOnly localToday,
        PassState pass,
        CancellationToken cancellationToken
    )
    {
        var terminatedOn = RetiredLineCandidates.TerminatedOn(record);
        LineOutcome Refuse(
            string url,
            string reason,
            InstrumentHistoryPage archive = null,
            bool stored = false
        ) => Refusal(market, history, record, terminatedOn, url, reason, archive, stored);

        // The venue's short name, from the last session table that lists the line.
        SessionResultRow named = null;
        SessionResultsPage namePage = null;
        for (
            var date = terminatedOn;
            named == null && date >= terminatedOn.AddDays(-pass.LookbackDays);
            date = date.AddDays(-1)
        )
        {
            var page = await pass.Session(
                date,
                async token =>
                {
                    var answer = await sessions.Fetch(date, token);
                    await RecordCapture(
                        market,
                        sessions.SourceKey,
                        sessions.TermsUrl,
                        venue,
                        answer.HasSession
                            ? DelayedTradeFetchOutcome.Served
                            : DelayedTradeFetchOutcome.NoSession,
                        answer.SourceUrl,
                        answer.Sha256,
                        answer.Bytes,
                        answer.Rows.Count,
                        date,
                        answer.FetchedAtUtc,
                        token
                    );
                    return answer;
                }
            );
            if (page.Error != null)
            {
                await RecordCapture(
                    market,
                    sessions.SourceKey,
                    sessions.TermsUrl,
                    venue,
                    DelayedTradeFetchOutcome.Unreadable,
                    sessions.SourceUrl(date),
                    null,
                    0,
                    0,
                    date,
                    DateTime.UtcNow,
                    cancellationToken
                );
                return Stop(market, record, sessions.SourceUrl(date), page.Error);
            }
            var rows = page.Page.Rows.Where(row => row.Isin == record.Isin).ToList();
            if (rows.Count > 1)
                return Refuse(page.Page.SourceUrl, "the session table lists the ISIN twice");
            named = rows.SingleOrDefault();
            namePage = page.Page;
        }
        if (named?.Name is not { } name)
            return Refuse(
                record.SourceUrl,
                $"no session table of the {pass.LookbackDays} days before its termination names the line"
            );

        InstrumentHistoryPage archive;
        await pass.Pace();
        try
        {
            archive = await history.FetchHistory(name, cancellationToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            await RecordCapture(
                market,
                history.SourceKey,
                history.TermsUrl,
                venue,
                DelayedTradeFetchOutcome.Unreadable,
                history.HistoryUrl(name),
                null,
                0,
                0,
                null,
                DateTime.UtcNow,
                cancellationToken
            );
            return Stop(market, record, history.HistoryUrl(name), exception);
        }
        await RecordCapture(
            market,
            history.SourceKey,
            history.TermsUrl,
            venue,
            DelayedTradeFetchOutcome.Served,
            archive.SourceUrl,
            archive.Sha256,
            archive.Bytes,
            archive.Rows.Count,
            archive.Rows.Count > 0 ? archive.Rows[^1].SessionDate : null,
            archive.FetchedAtUtc,
            cancellationToken
        );
        if (ReadsWrong(archive, record, named.Currency, terminatedOn) is { } wrong)
            return Refuse(archive.SourceUrl, wrong, archive);
        var delistedOn = archive.Rows[^1].SessionDate;

        var issuer = await ConfirmIssuer(record, cancellationToken);
        if (issuer.Error != null)
            return Stop(market, record, record.SourceUrl, issuer.Error);
        if (issuer.Refusal != null)
            return Refuse(record.SourceUrl, issuer.Refusal, archive);

        Guid listingId;
        try
        {
            listingId = await identityImporter.ImportListing(
                Input(
                    market,
                    venue,
                    record,
                    name,
                    named.Currency,
                    archive,
                    namePage,
                    issuer.Identity,
                    delistedOn
                ),
                cancellationToken
            );
        }
        catch (InvalidDataException exception)
        {
            return Refuse(archive.SourceUrl, exception.Message, archive);
        }

        var target = await Reference(listingId, cancellationToken);
        if (target is not { IdentityState: EquityIdentityState.Verified })
            return Refuse(
                archive.SourceUrl,
                "the stored line is not verified",
                archive,
                stored: true
            );
        RetiredHistoryWrite written;
        try
        {
            written = await barWriter.WriteRetiredHistory(
                target,
                archive.Rows,
                localToday,
                cancellationToken
            );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            return Stop(market, record, archive.SourceUrl, exception);
        }
        // The line changed between its identity write and its history: the next pass reads it again.
        if (written.IdentityRefused)
            return Stop(
                market,
                record,
                archive.SourceUrl,
                "the line changed before its history was written"
            );

        var traded = archive.Rows.Count(row => row.Result.Traded);
        logger.Log(
            written.FeedSeries ? LogLevel.Warning : LogLevel.Information,
            "{Market} retired line {Symbol} ({Isin}) stored delisted on {DelistedOn}: {Rows} sessions, {Traded} traded, {Inserted} inserted, {Rederived} re-derived, {Unchanged} unchanged, {Invalid} invalid, {Events} adjustment events{FeedSeries}",
            market.Code,
            $"{venue}:{target.Ticker}",
            record.Isin,
            delistedOn,
            archive.Rows.Count,
            traded,
            written.Inserted,
            written.Rederived,
            written.Unchanged,
            written.SkippedInvalid,
            written.AdjustmentEvents,
            written.FeedSeries
                ? "; its series holds daily price feed bars, so none was written"
                : ""
        );
        return new LineOutcome(
            new DelayedTradeImportPartition
            {
                Dataset = DelayedTradeDataset.RetiredLineHistory,
                ScopeKey = DelayedTradeDataset.RetiredLineScope(market.Code, record.Isin),
                PartitionDate = delistedOn,
                SourceUrl = archive.SourceUrl.TruncateToFit(500),
                TermsUrl = history.TermsUrl.TruncateToFit(500),
                FileSha256 = archive.Sha256,
                FileBytes = archive.Bytes,
                IsinCount = archive.Rows.Count,
                MatchedCount = 1,
                BarsInserted = written.Inserted,
                BarsRederived = written.Rederived,
                BarsSkippedInvalid = written.SkippedInvalid,
                BarsSkippedBasis = written.FeedSeries ? traded : 0,
            },
            null
        );
    }

    // Why the venue's archive cannot be the line's history, or null when it can: it must hold the line's sessions and
    // only them, in the currency its session table states, none after the register's termination, and some traded.
    internal static string ReadsWrong(
        InstrumentHistoryPage archive,
        TerminatedLineRecord record,
        string currency,
        DateOnly terminatedOn
    )
    {
        if (archive.Rows.Count == 0)
            return "the venue's archive holds no session under the name";
        if (archive.Rows.Any(row => row.Result.Isin != record.Isin))
            return "the venue's archive of the name holds another line's sessions";
        if (archive.Rows.Any(row => row.Result.Currency != currency))
            return "the venue's archive quotes the line in more than one currency";
        if (archive.Rows[^1].SessionDate > terminatedOn)
            return "the venue's archive lists sessions after the register's termination";
        return archive.Rows.Any(row => row.Result.Traded)
            ? null
            : "the venue's archive holds no traded session";
    }

    // The register's LEI, confirmed by GLEIF's record of it. A delisted company is often merged away, so any entity or
    // registration status is accepted: the record itself is the evidence. A failed request leaves the line due.
    private async Task<IssuerCheck> ConfirmIssuer(
        TerminatedLineRecord record,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var identity = await gleifClient.GetIssuerForLei(record.Lei, cancellationToken);
            return identity?.LegalEntityIdentifier == record.Lei
                ? new IssuerCheck(identity, null, null)
                : new IssuerCheck(null, "GLEIF did not confirm the register's LEI", null);
        }
        catch (InvalidDataException exception)
        {
            return new IssuerCheck(null, exception.Message, null);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            return new IssuerCheck(null, null, exception);
        }
    }

    internal static EquityDirectoryListingInput Input(
        EquityMarket market,
        string venue,
        TerminatedLineRecord record,
        string name,
        string currency,
        InstrumentHistoryPage archive,
        SessionResultsPage namePage,
        GleifIssuerIdentity issuer,
        DateOnly delistedOn
    )
    {
        var quoted = EquityQuotationUnits.TryResolve(currency, out var unit, out var multiplier);
        var listedOn = record.TradingStartedAt is { } started
            ? DateOnly.FromDateTime(started)
            : (DateOnly?)null;
        return new EquityDirectoryListingInput
        {
            Source = IdentitySource,
            SourceIssuerIdentifier = record.Lei,
            IssuerName = issuer.LegalName ?? record.FullName ?? name,
            IssuerNameAliases = new[] { record.FullName, name }
                .Where(alias => !string.IsNullOrWhiteSpace(alias))
                .ToList(),
            LegalEntityIdentifier = record.Lei,
            // GLEIF's record of the LEI names no securities, so the line claims only its own ISIN.
            RelatedIsins = [record.Isin],
            Isin = record.Isin,
            ListedOn = listedOn <= delistedOn ? listedOn : null,
            DelistedOn = delistedOn,
            Ticker = name,
            MarketIdentifierCode = venue,
            MarketCountryCode = market.CountryCode,
            TradingCurrency = quoted ? unit : null,
            QuoteUnitMultiplier = quoted ? multiplier : null,
            SourceUrl = archive.SourceUrl,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    Market = market.Code,
                    Register = record,
                    Issuer = new
                    {
                        issuer.LegalEntityIdentifier,
                        issuer.LegalName,
                        issuer.Jurisdiction,
                        issuer.EntityStatus,
                        issuer.RegistrationStatus,
                        issuer.SourceUrl,
                    },
                    SessionTable = new
                    {
                        namePage.SessionDate,
                        namePage.SourceUrl,
                        namePage.Sha256,
                        Name = name,
                        Currency = currency,
                    },
                    Archive = new
                    {
                        archive.SourceUrl,
                        archive.Sha256,
                        Sessions = archive.Rows.Count,
                        First = archive.Rows[0].SessionDate,
                        Last = delistedOn,
                    },
                }
            ),
        };
    }

    private async Task<DelayedTradeListingReference> Reference(
        Guid listingId,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<EquityListingRepository>()
            .GetAll()
            .Where(listing => listing.Id == listingId)
            .Select(listing => new DelayedTradeListingReference(
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Security.Isin,
                listing.MarketIdentifierCode,
                listing.Ticker,
                listing.TradingCurrency,
                listing.QuoteUnitMultiplier,
                listing.IdentityState,
                listing.Active
            ))
            .SingleOrDefaultAsync(cancellationToken);
    }

    // A refusal for good: logged, and marked so the line is never asked again under this dataset version.
    private LineOutcome Refusal(
        EquityMarket market,
        IInstrumentHistorySource history,
        TerminatedLineRecord record,
        DateOnly terminatedOn,
        string url,
        string reason,
        InstrumentHistoryPage archive,
        bool stored
    )
    {
        logger.LogWarning(
            "{Market} retired line {Isin} refused{Stored}: {Reason}",
            market.Code,
            record.Isin,
            stored ? " after its identity was stored" : "",
            reason
        );
        return new LineOutcome(
            new DelayedTradeImportPartition
            {
                Dataset = DelayedTradeDataset.RetiredLineHistory,
                ScopeKey = DelayedTradeDataset.RetiredLineScope(market.Code, record.Isin),
                PartitionDate = terminatedOn,
                SourceUrl = url.TruncateToFit(500),
                TermsUrl = history.TermsUrl.TruncateToFit(500),
                FileSha256 = archive?.Sha256,
                FileBytes = archive?.Bytes ?? 0,
                IsinCount = archive?.Rows.Count ?? 0,
            },
            null
        );
    }

    private LineOutcome Stop(
        EquityMarket market,
        TerminatedLineRecord record,
        string url,
        Exception exception
    )
    {
        logger.LogWarning(
            exception,
            "{Market} retired line {Isin}: {Url} unreadable; the line stays due",
            market.Code,
            record.Isin,
            url
        );
        return new LineOutcome(null, $"{record.Isin}: {exception.Message}");
    }

    private LineOutcome Stop(
        EquityMarket market,
        TerminatedLineRecord record,
        string url,
        string reason
    )
    {
        logger.LogWarning(
            "{Market} retired line {Isin}: {Reason} ({Url}); the line stays due",
            market.Code,
            record.Isin,
            reason,
            url
        );
        return new LineOutcome(null, $"{record.Isin}: {reason}");
    }

    private async Task Mark(
        DelayedTradeImportPartition partition,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = scopeFactory.CreateScope();
        var repository =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
        partition.ImportedAt = DateTime.UtcNow;
        repository.Add(partition);
        await repository.SaveChanges();
    }

    private async Task RecordCapture(
        EquityMarket market,
        string sourceKey,
        string termsUrl,
        string venue,
        DelayedTradeFetchOutcome outcome,
        string sourceUrl,
        string sha256,
        long bytes,
        int rows,
        DateOnly? sessionDate,
        DateTime fetchedAtUtc,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = scopeFactory.CreateScope();
        var captures =
            scope.ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>();
        captures.Add(
            new DelayedTradeFileCapture
            {
                SourceKey = sourceKey,
                LocationCode = venue,
                MarketCode = market.Code,
                Window = DelayedTradeWindow.PreviousSession,
                Outcome = outcome,
                SourceUrl = sourceUrl.TruncateToFit(500),
                TermsUrl = termsUrl.TruncateToFit(500),
                Sha256 = sha256,
                Bytes = bytes,
                Rows = rows,
                SessionDate = sessionDate,
                FetchedAtUtc = fetchedAtUtc,
            }
        );
        await captures.SaveChanges();
    }

    // A line's marker to write, or the reason the pass stops with the line still due.
    private sealed record LineOutcome(DelayedTradeImportPartition Marker, string Error);

    private sealed record IssuerCheck(
        GleifIssuerIdentity Identity,
        string Refusal,
        Exception Error
    );

    // One pass's venue requests: paced, and each session table asked at most once, since neighbouring lines often left
    // on the same days.
    private sealed class PassState(DelayedTradeScraperOptions settings, CancellationToken token)
    {
        private readonly Dictionary<
            DateOnly,
            (SessionResultsPage Page, Exception Error)
        > _sessions = [];

        public int Requested { get; private set; }

        public int LookbackDays { get; } = Math.Max(0, settings.RetiredLineNameLookbackDays);

        public async Task Pace()
        {
            if (Requested > 0 && settings.RetiredLinesRequestDelaySeconds > 0)
                await Task.Delay(
                    TimeSpan.FromSeconds(settings.RetiredLinesRequestDelaySeconds),
                    token
                );
            Requested++;
        }

        public async Task<(SessionResultsPage Page, Exception Error)> Session(
            DateOnly date,
            Func<CancellationToken, Task<SessionResultsPage>> fetch
        )
        {
            if (_sessions.TryGetValue(date, out var known))
                return known;
            await Pace();
            try
            {
                known = (await fetch(token), null);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                known = (null, exception);
            }
            _sessions[date] = known;
            return known;
        }
    }
}
