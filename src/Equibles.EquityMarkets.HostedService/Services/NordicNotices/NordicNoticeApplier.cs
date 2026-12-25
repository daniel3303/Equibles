using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Identity;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// Keeps a Nordic market's lines right while the exchange's share list cannot be read, from the exchange's own notices and
// the FIRDS register. It writes under its own source, never the list's snapshot or the market's registration, so the first
// list that answers again governs every line it touched.
public class NordicNoticeApplier(
    IServiceScopeFactory scopeFactory,
    NordicNoticeArchive archive,
    NordicNoticeSuccessions successions,
    EquityMarketPassGate gate,
    TimeProvider clock,
    ILogger<NordicNoticeApplier> logger
)
{
    public const string Source = "nasdaq-nordic-notices";

    // Notices are read from before the last good list too: one of them can already announce an event after it.
    private static readonly TimeSpan NoticeLead = TimeSpan.FromDays(365);
    private static readonly TimeSpan IdentityBudget = TimeSpan.FromMinutes(5);

    // The catalog market of one Nordic exchange; the directory source reads the same pairing the other way.
    public static EquityMarket Market(NasdaqNordicMarket nasdaq) =>
        EquityMarketCatalog.TryGet("nasdaq-" + nasdaq.Slug);

    // Null when nothing was decided: the list answers, no list was ever read, the register is not loaded, or the market's
    // own pass is running.
    public async Task<NordicNoticePassResult> Apply(
        NasdaqNordicMarket nasdaq,
        CancellationToken stoppingToken
    )
    {
        var market = Market(nasdaq);
        using var turn = gate.TryEnter(market.Code);
        if (turn == null)
            return null;
        if (await FailingSince(market, stoppingToken) is not { } refreshedAt)
            return null;
        var now = clock.GetUtcNow().UtcDateTime;
        var notices = await archive.Read(refreshedAt - NoticeLead, stoppingToken);
        var standing = NordicNoticeTimeline.Standing(market, nasdaq, notices, refreshedAt);
        var due = NordicNoticeTimeline.Due(standing, now);
        var coming = standing.Where(claim => claim.EffectiveAt > now).ToList();
        var pass = new Pass(market, nasdaq, now, refreshedAt, standing, [.. due, .. coming]);
        foreach (var claim in due)
        {
            stoppingToken.ThrowIfCancellationRequested();
            await Isolate(
                pass,
                $"{claim.Isin} {Doing(claim.Step)} {nasdaq.NoticeName(claim.Board)}",
                claim.Notice.Address.ToString(),
                claim.Held != null
                    ? _ => Task.FromResult(claim.Held)
                    : token =>
                        claim.Step switch
                        {
                            NordicNoticeStep.Arrival => Admit(pass, claim, token),
                            NordicNoticeStep.IsinChange => Renumber(pass, claim, token),
                            NordicNoticeStep.SymbolChange => Rename(pass, claim, token),
                            _ => Leave(pass, claim, token),
                        },
                stoppingToken
            );
        }
        pass.Result.Pending.AddRange(
            coming.Select(claim =>
                $"{claim.Isin} {Doing(claim.Step)} {nasdaq.NoticeName(claim.Board)} at {claim.EffectiveAt:u}"
                + (claim.Held == null ? "" : $", but {claim.Held}")
            )
        );
        foreach (var board in NasdaqNordicMarket.Categories)
        {
            foreach (var ended in await EndedLines(pass, board, stoppingToken))
            {
                await Isolate(
                    pass,
                    $"{ended.Isin} ended on {nasdaq.NoticeName(board)} in the register",
                    ended.Key,
                    token => EndOnTheRegister(pass, board, ended, token),
                    stoppingToken
                );
            }
        }
        pass.Result.UnexplainedStarts.AddRange(await UnexplainedStarts(pass, stoppingToken));
        return pass.Result;
    }

    // The market's last good list, while its newest pass failed; null while the list governs or nothing can be checked.
    private async Task<DateTime?> FailingSince(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var row = await scope
            .ServiceProvider.GetRequiredService<EquityMarketRegistrationRepository>()
            .GetAll()
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Code == market.Code, cancellationToken);
        return
            row is { LastError: not null, DirectoryRefreshedAt: { } refreshedAt }
            && await scope
                .ServiceProvider.GetRequiredService<FirdsImportRunRepository>()
                .HasFullImport(market.FirdsAuthority, cancellationToken: cancellationToken)
            ? refreshedAt
            : null;
    }

    // One event's failure or refusal is its own: it is recorded with its reason and the pass goes on. The step returns why
    // the event still waits, or null once nothing is left to do for it.
    private async Task Isolate(
        Pass pass,
        string subject,
        string evidence,
        Func<CancellationToken, Task<string>> step,
        CancellationToken stoppingToken
    )
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        attempt.CancelAfter(IdentityBudget);
        string waits;
        try
        {
            waits = await step(attempt.Token);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            logger.LogWarning(
                exception,
                "{Market}: {Subject} could not be applied ({Evidence})",
                pass.Market.Code,
                subject,
                evidence
            );
            waits = exception.Message;
        }
        if (waits != null)
            pass.Result.Pending.Add($"{subject} ({evidence}): {waits}");
    }

    private async Task<string> Admit(
        Pass pass,
        NordicNoticeClaim claim,
        CancellationToken cancellationToken
    )
    {
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            var mic = pass.Nasdaq.MarketIdentifierCode(claim.Board);
            if (await Stands(listings, claim.Isin, mic, cancellationToken))
                return null;
        }
        var waits = await Import(pass, claim, claim.Event.Symbol, null, cancellationToken);
        if (waits == null)
            pass.Result.Admitted++;
        return waits;
    }

    // The line keeps its record and its history and takes the new symbol.
    private async Task<string> Rename(
        Pass pass,
        NordicNoticeClaim claim,
        CancellationToken cancellationToken
    )
    {
        var stated = claim.Event;
        if (await Held(pass, claim.Board, stated.Isin, cancellationToken) is not { } line)
            return "the share has no verified line on that board";
        if (line.Ticker == EquityMarketDirectorySymbol.Normalize(stated.Symbol))
            return null;
        if (line.Ticker != EquityMarketDirectorySymbol.Normalize(stated.FormerSymbol))
            return $"the notice names {stated.FormerSymbol} where the line is {line.Ticker}";
        if (stated.Conditional)
            return "its wording is conditional and the register never states a symbol";
        var waits = await Import(pass, claim, stated.Symbol, line, cancellationToken);
        if (waits == null)
            pass.Result.Renamed++;
        return waits;
    }

    // The line under the new ISIN is prepared in full before the write that ends the old one, and until it can be the old
    // line stays: a company never vanishes because its share was renumbered.
    private async Task<string> Renumber(
        Pass pass,
        NordicNoticeClaim claim,
        CancellationToken cancellationToken
    )
    {
        var stated = claim.Event;
        var mic = pass.Nasdaq.MarketIdentifierCode(claim.Board);
        var line = await Held(pass, claim.Board, stated.FormerIsin, cancellationToken);
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            if (await Stands(listings, stated.Isin, mic, cancellationToken))
            {
                if (line != null)
                    await Withdraw(
                        pass,
                        stated.FormerIsin,
                        mic,
                        line.Ticker,
                        claim.Notice.Address.ToString(),
                        Evidence(claim),
                        cancellationToken
                    );
                await successions.Record(pass.Nasdaq, claim, cancellationToken);
                return null;
            }
        }
        if (line == null)
            return $"{stated.FormerIsin}, which it replaces, has no verified line on that board";
        if (
            stated.FormerSymbol != null
            && line.Ticker != EquityMarketDirectorySymbol.Normalize(stated.FormerSymbol)
        )
            return $"the notice names {stated.FormerSymbol} where the line is {line.Ticker}";
        var waits = await Import(
            pass,
            claim,
            stated.Symbol ?? line.Ticker,
            line,
            cancellationToken
        );
        if (waits == null)
            pass.Result.Renumbered++;
        return waits;
    }

    // Takes a stated line through the checks and the writer a row of the exchange's own list goes through. The held line is
    // the one a change speaks of; null for an arrival.
    private async Task<string> Import(
        Pass pass,
        NordicNoticeClaim claim,
        string statedSymbol,
        HeldLine held,
        CancellationToken cancellationToken
    )
    {
        var (market, stated, now) = (pass.Market, claim.Event, pass.Now);
        var mic = pass.Nasdaq.MarketIdentifierCode(claim.Board);
        var symbol = EquityMarketDirectorySymbol.Normalize(statedSymbol);
        if (symbol == null)
            return "its symbol is outside the listing contract";
        EquityMarketDirectoryRow row;
        EquityMarketDirectoryAdmission admission;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            var lines = await BoardShares(scope.ServiceProvider, pass, claim.Board)
                .Where(line => line.Isin == stated.Isin && line.FirstTradeDate <= now)
                .ToListAsync(cancellationToken);
            if (lines.Count == 0)
                return "the register shows no share trading on that board yet";
            if (lines.Any(IsTemporary))
                return "the register files it as a temporary share";
            var firds = lines
                .OrderBy(line => line.Mic == line.RelevantTradingVenue ? 0 : 1)
                .ThenBy(line => line.Mic, StringComparer.Ordinal)
                .First();
            if (firds.Lei == null)
                return "the register names no issuer for it";
            if (
                stated.FormerIsin != null
                && !await IssuedBy(
                    scope.ServiceProvider,
                    pass,
                    claim.Board,
                    stated.FormerIsin,
                    firds.Lei,
                    cancellationToken
                )
            )
                return "the register names another issuer than for the ISIN it replaces";
            var currency =
                held != null
                    ? held.Unit
                    : await Unit(scope.ServiceProvider, pass, claim, firds, cancellationToken);
            if (!EquityQuotationUnits.TryResolve(currency, out _, out _))
                return "neither the notice nor a verified line it leaves states its quotation unit";
            if (
                held == null
                && await SecondShare(listings, market, stated, firds.Lei, [], cancellationToken)
            )
                return "its issuer already has another share on the market";
            row = new EquityMarketDirectoryRow
            {
                Isin = stated.Isin,
                MarketIdentifierCode = mic,
                Symbol = symbol,
                ReportedCurrency = currency,
                SourceUrl = claim.Notice.Address.Uri,
            };
            admission = await EquityMarketDirectoryRowPreparer.AdmitShare(
                scope.ServiceProvider,
                market,
                row,
                firds,
                now,
                cancellationToken
            );
            if (admission == null)
                return "the register does not place the share's home on the market";
        }
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var input = await scope
                .ServiceProvider.GetRequiredService<EquityMarketDirectoryRowPreparer>()
                .Prepare(
                    market,
                    Source,
                    row,
                    new EquityMarketDirectoryProduct
                    {
                        SourceIssuerIdentifier = admission.Firds.Lei,
                        SourceUrl = row.SourceUrl,
                        ReportedCurrency = row.ReportedCurrency,
                        Evidence = Evidence(claim),
                    },
                    admission,
                    products: false,
                    now,
                    cancellationToken
                );
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            // GLEIF can place the share under a company the register's own issuer code did not lead to.
            if (
                held == null
                && await SecondShare(
                    listings,
                    market,
                    stated,
                    input.LegalEntityIdentifier,
                    input.RelatedIsins,
                    cancellationToken
                )
            )
                return "its issuer already has another share on the market";
            input.RejoinsWithdrawnLine = true;
            input.ReplacesIsin = stated.FormerIsin;
            input.ReplacedOn = stated.FormerIsin == null ? null : stated.FirstTradingDay;
            await scope
                .ServiceProvider.GetRequiredService<EquityDirectoryIdentityImporter>()
                .ImportListing(input, cancellationToken);
            if (!await Stands(listings, stated.Isin, mic, cancellationToken))
                return "its line is stored but not verified";
        }
        logger.LogInformation(
            "{Market}: {Isin} listed as {Symbol} on {Mic} from notice {Notice}",
            market.Code,
            stated.Isin,
            symbol,
            mic,
            claim.Notice.Address
        );
        return null;
    }

    private async Task<string> Leave(
        Pass pass,
        NordicNoticeClaim claim,
        CancellationToken cancellationToken
    )
    {
        var stated = claim.Event;
        var mic = pass.Nasdaq.MarketIdentifierCode(claim.Board);
        string ticker;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            var tickers = await Listed(listings)
                .Where(line =>
                    line.Security.Isin == stated.Isin && line.MarketIdentifierCode == mic
                )
                .Select(line => line.Ticker)
                .ToListAsync(cancellationToken);
            if (tickers.Count == 0)
                return null;
            if (tickers.Count > 1)
                return "the share has several lines on that board";
            ticker = tickers[0];
            if (stated.ToBoard is { } joined)
            {
                if (
                    !await Stands(
                        listings,
                        stated.Isin,
                        pass.Nasdaq.MarketIdentifierCode(joined),
                        cancellationToken
                    )
                )
                    return "its line on the board it joins is not stored yet";
            }
            else if (EquityMarketDirectorySymbol.Normalize(stated.Symbol) != ticker)
                return $"the notice names {stated.Symbol} where the line is {ticker}";
            else if (
                stated.Conditional
                && !(
                    await Ended(
                        scope.ServiceProvider,
                        pass,
                        claim.Board,
                        [stated.Isin],
                        cancellationToken
                    )
                ).Contains(stated.Isin)
            )
                return "its wording is conditional and the register still shows the line";
        }
        await Withdraw(
            pass,
            stated.Isin,
            mic,
            ticker,
            claim.Notice.Address.ToString(),
            Evidence(claim),
            cancellationToken
        );
        return null;
    }

    // Withdraws a line the register ended on its own board, once the day it ended is over on the market's clock.
    private async Task<string> EndOnTheRegister(
        Pass pass,
        NasdaqNordicCategory board,
        EndedLine ended,
        CancellationToken cancellationToken
    )
    {
        var other = Other(board);
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var successors = await Successors(
                scope.ServiceProvider,
                pass,
                board,
                ended,
                cancellationToken
            );
            if (successors.Count > 0)
            {
                // The share may trade on under one of them, and no notice said so in words that were understood.
                pass.Result.UnexplainedEnds.Add(
                    $"{ended.Isin} on {pass.Nasdaq.NoticeName(board)}, whose issuer has {string.Join(", ", successors)} live there without a line"
                );
                return null;
            }
            var movedOn = await BoardShares(scope.ServiceProvider, pass, other)
                .AnyAsync(line => line.Isin == ended.Isin, cancellationToken);
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            if (
                movedOn
                && !await Stands(
                    listings,
                    ended.Isin,
                    pass.Nasdaq.MarketIdentifierCode(other),
                    cancellationToken
                )
            )
            {
                // The register never states the symbol a share takes on its new board, so the line stays where it is.
                pass.Result.UnexplainedEnds.Add(
                    $"{ended.Isin} on {pass.Nasdaq.NoticeName(board)}, live on {pass.Nasdaq.NoticeName(other)}"
                );
                return null;
            }
        }
        await Withdraw(
            pass,
            ended.Isin,
            ended.Mic,
            ended.Ticker,
            ended.Key,
            new { Register = ended.Rows },
            cancellationToken
        );
        return null;
    }

    private async Task Withdraw(
        Pass pass,
        string isin,
        string mic,
        string ticker,
        string key,
        object evidence,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var withdrawn = await scope
            .ServiceProvider.GetRequiredService<EquityDirectorySnapshotManager>()
            .Withdraw(
                new EquityDirectoryWithdrawalInput
                {
                    Source = Source,
                    SourceRecordKey = key,
                    PayloadJson = JsonSerializer.Serialize(
                        new
                        {
                            Market = pass.Market.Code,
                            Withdraws = new
                            {
                                Isin = isin,
                                MarketIdentifierCode = mic,
                                Symbol = ticker,
                            },
                            Evidence = evidence,
                        }
                    ),
                    MarketCountryCode = pass.Market.CountryCode,
                    MarketIdentifierCode = mic,
                    Isin = isin,
                    Ticker = ticker,
                    ExtendedSessionMarketIdentifierCodes = EquityMarketCatalog.ExtendedSessionCodes,
                    MarketCurrencies = EquityMarketCatalog.MarketCurrencies,
                },
                cancellationToken
            );
        if (!withdrawn)
            return;
        pass.Result.Withdrawn++;
        logger.LogInformation(
            "{Market}: {Isin} {Symbol} withdrawn from {Mic} on {Evidence}",
            pass.Market.Code,
            isin,
            ticker,
            mic,
            key
        );
    }

    // Other shares of the ended line's issuer that the register shows on its board and the directory does not list there.
    private static async Task<List<string>> Successors(
        IServiceProvider services,
        Pass pass,
        NasdaqNordicCategory board,
        EndedLine ended,
        CancellationToken cancellationToken
    )
    {
        var issuers = ended.Issuers.ToArray();
        var live = await BoardShares(services, pass, board)
            .Where(line => line.Isin != ended.Isin && issuers.Contains(line.Lei))
            .ToListAsync(cancellationToken);
        var isins = live.Where(line => !IsTemporary(line)).Select(line => line.Isin).ToHashSet();
        var listed = await Listed(services.GetRequiredService<EquityListingRepository>())
            .Where(line =>
                line.MarketIdentifierCode == ended.Mic && isins.Contains(line.Security.Isin)
            )
            .Select(line => line.Security.Isin)
            .ToListAsync(cancellationToken);
        return isins.Except(listed).Order(StringComparer.Ordinal).ToList();
    }

    // The board's listed lines whose every register row there ended since the last good list. A row can end months after its
    // share moved, so the other board's rows never count. A share a notice still brings to the other board is the move's,
    // and one a notice renumbers is the change's.
    private async Task<List<EndedLine>> EndedLines(
        Pass pass,
        NasdaqNordicCategory board,
        CancellationToken cancellationToken
    )
    {
        var mic = pass.Nasdaq.MarketIdentifierCode(board);
        await using var scope = scopeFactory.CreateAsyncScope();
        var lines = await Listed(
                scope.ServiceProvider.GetRequiredService<EquityListingRepository>()
            )
            .Where(line => line.MarketIdentifierCode == mic && line.Security.Isin != null)
            .Select(line => new { line.Security.Isin, line.Ticker })
            .ToListAsync(cancellationToken);
        var followed = pass
            .Open.Where(claim => claim.Step == NordicNoticeStep.Arrival && claim.Board != board)
            .Select(claim => claim.Isin)
            .Concat(
                pass.Open.Where(claim =>
                        claim.Step == NordicNoticeStep.IsinChange && claim.Board == board
                    )
                    .Select(claim => claim.Event.FormerIsin)
            )
            .ToHashSet(StringComparer.Ordinal);
        var ended = await Ended(
            scope.ServiceProvider,
            pass,
            board,
            lines.Select(line => line.Isin).Where(isin => !followed.Contains(isin)).ToList(),
            cancellationToken
        );
        if (ended.Count == 0)
            return [];
        var codes = pass.Nasdaq.RegisterCodes(board).ToArray();
        var rows = (
            await scope
                .ServiceProvider.GetRequiredService<FirdsInstrumentRecordRepository>()
                .GetAll()
                .AsNoTracking()
                .Where(row =>
                    row.Authority == pass.Market.FirdsAuthority
                    && ended.Contains(row.Isin)
                    && codes.Contains(row.Mic)
                )
                .OrderBy(row => row.Mic)
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.Isin, StringComparer.Ordinal);
        return lines
            .Where(line => ended.Contains(line.Isin))
            .Where(line =>
            {
                var end = rows[line.Isin].Max(EndOf);
                return end > pass.RefreshedAt
                    && NordicNoticeTimeline.Midnight(
                        pass.Market,
                        DateOnly.FromDateTime(end).AddDays(1)
                    ) <= pass.Now;
            })
            .Select(line => new EndedLine(
                line.Isin,
                mic,
                line.Ticker,
                $"firds:{pass.Market.FirdsAuthority}:{line.Isin}:{mic}",
                rows[line.Isin].Select(row => row.Lei).Where(lei => lei != null).ToHashSet(),
                rows[line.Isin]
                    .Select(row =>
                        (object)
                            new
                            {
                                row.Mic,
                                row.Cfi,
                                row.TerminationDate,
                                row.RemovedAt,
                            }
                    )
                    .ToList()
            ))
            .ToList();
    }

    // Shares the register first shows on a board since the last good list, homed on the market, that have no line there and
    // no notice announcing them.
    private async Task<List<string>> UnexplainedStarts(
        Pass pass,
        CancellationToken cancellationToken
    )
    {
        var starts = new List<string>();
        await using var scope = scopeFactory.CreateAsyncScope();
        var homeVenues = pass.Market.HomeVenueCodes.ToArray();
        foreach (var board in NasdaqNordicMarket.Categories)
        {
            var mic = pass.Nasdaq.MarketIdentifierCode(board);
            var shares = await BoardShares(scope.ServiceProvider, pass, board)
                .Where(line => homeVenues.Contains(line.RelevantTradingVenue))
                .Where(line => line.FirstTradeDate <= pass.Now)
                .ToListAsync(cancellationToken);
            var started = shares
                .Where(line => !IsTemporary(line))
                .GroupBy(line => line.Isin, StringComparer.Ordinal)
                .Where(lines => lines.Min(line => line.FirstTradeDate) > pass.RefreshedAt)
                .Select(lines => lines.Key)
                .Except(
                    pass.Standing.Where(claim =>
                            claim.Step is NordicNoticeStep.Arrival or NordicNoticeStep.IsinChange
                            && claim.Board == board
                        )
                        .Select(claim => claim.Isin),
                    StringComparer.Ordinal
                )
                .ToList();
            var listed = await Listed(
                    scope.ServiceProvider.GetRequiredService<EquityListingRepository>()
                )
                .Where(line =>
                    line.MarketIdentifierCode == mic && started.Contains(line.Security.Isin)
                )
                .Select(line => line.Security.Isin)
                .ToListAsync(cancellationToken);
            starts.AddRange(
                started
                    .Except(listed, StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .Select(isin => $"{isin} on {pass.Nasdaq.NoticeName(board)}")
            );
        }
        return starts;
    }

    // The register's live shares on one board's own codes. The market's codes together would let the board a share is
    // leaving stand for the one it joins.
    private static IQueryable<FirdsInstrumentRecord> BoardShares(
        IServiceProvider services,
        Pass pass,
        NasdaqNordicCategory board
    )
    {
        var codes = pass.Nasdaq.RegisterCodes(board).ToArray();
        return services
            .GetRequiredService<FirdsInstrumentRecordRepository>()
            .GetLiveShares(pass.Now)
            .AsNoTracking()
            .Where(line =>
                line.Authority == pass.Market.FirdsAuthority && codes.Contains(line.Mic)
            );
    }

    private static Task<HashSet<string>> Ended(
        IServiceProvider services,
        Pass pass,
        NasdaqNordicCategory board,
        IReadOnlyCollection<string> isins,
        CancellationToken cancellationToken
    ) =>
        services
            .GetRequiredService<FirdsInstrumentRecordRepository>()
            .GetEndedIsins(
                isins,
                pass.Market.FirdsAuthority,
                pass.Nasdaq.RegisterCodes(board),
                pass.Now,
                cancellationToken
            );

    private static IQueryable<EquityListing> Listed(EquityListingRepository listings) =>
        listings.GetAll().Where(line => line.Active && line.IsDirectoryListed);

    private static Task<bool> Stands(
        EquityListingRepository listings,
        string isin,
        string mic,
        CancellationToken cancellationToken
    ) =>
        Listed(listings)
            .AnyAsync(
                line =>
                    line.IdentityState == EquityIdentityState.Verified
                    && line.MarketIdentifierCode == mic
                    && line.Security.Isin == isin,
                cancellationToken
            );

    private async Task<HeldLine> Held(
        Pass pass,
        NasdaqNordicCategory board,
        string isin,
        CancellationToken cancellationToken
    )
    {
        var mic = pass.Nasdaq.MarketIdentifierCode(board);
        await using var scope = scopeFactory.CreateAsyncScope();
        var lines = await Listed(
                scope.ServiceProvider.GetRequiredService<EquityListingRepository>()
            )
            .Where(line =>
                line.IdentityState == EquityIdentityState.Verified
                && line.MarketIdentifierCode == mic
                && line.Security.Isin == isin
            )
            .Select(line => new
            {
                line.Ticker,
                line.TradingCurrency,
                line.QuoteUnitMultiplier,
            })
            .ToListAsync(cancellationToken);
        return lines is [var held]
            ? new HeldLine(held.Ticker, UnitOf(held.TradingCurrency, held.QuoteUnitMultiplier))
            : null;
    }

    // Whether the register, now or before, names the issuer for an ISIN on the board.
    private static Task<bool> IssuedBy(
        IServiceProvider services,
        Pass pass,
        NasdaqNordicCategory board,
        string isin,
        string lei,
        CancellationToken cancellationToken
    )
    {
        var codes = pass.Nasdaq.RegisterCodes(board).ToArray();
        return services
            .GetRequiredService<FirdsInstrumentRecordRepository>()
            .GetAll()
            .AnyAsync(
                row =>
                    row.Authority == pass.Market.FirdsAuthority
                    && row.Isin == isin
                    && codes.Contains(row.Mic)
                    && row.Lei == lei,
                cancellationToken
            );
    }

    // The unit an arriving share is quoted in: the notice's own word, or its segment's name where the register agrees. A
    // move keeps the unit of the line it leaves. An admission that states neither takes the market's currency only where
    // the register agrees and the board quotes nothing else.
    private static async Task<string> Unit(
        IServiceProvider services,
        Pass pass,
        NordicNoticeClaim claim,
        FirdsInstrumentRecord firds,
        CancellationToken cancellationToken
    )
    {
        var stated = claim.Event;
        if (stated.TradingCurrency != null)
            return stated.TradingCurrency;
        if (stated.SegmentCurrency != null && stated.SegmentCurrency == firds.Currency)
            return stated.SegmentCurrency;
        var listings = services.GetRequiredService<EquityListingRepository>();
        if (stated.FromBoard is { } left)
            return await LeftUnit(
                listings,
                pass.Nasdaq.MarketIdentifierCode(left),
                stated.Isin,
                cancellationToken
            );
        if (firds.Currency != pass.Market.Currency)
            return null;
        var mic = pass.Nasdaq.MarketIdentifierCode(claim.Board);
        var units = await listings
            .GetAll()
            .Where(line =>
                line.Active
                && line.IdentityState == EquityIdentityState.Verified
                && line.MarketIdentifierCode == mic
            )
            .Select(line => new { line.TradingCurrency, line.QuoteUnitMultiplier })
            .Distinct()
            .ToListAsync(cancellationToken);
        return
            units is [var unit]
            && unit.TradingCurrency == pass.Market.Currency
            && unit.QuoteUnitMultiplier == 1m
            ? pass.Market.Currency
            : null;
    }

    // The unit of the verified line a move leaves; null when no such line exists. Withdrawn lines count: the register can
    // end the old line before the new one is admitted.
    private static async Task<string> LeftUnit(
        EquityListingRepository listings,
        string mic,
        string isin,
        CancellationToken cancellationToken
    )
    {
        var units = await listings
            .GetAll()
            .Where(line =>
                line.IdentityState == EquityIdentityState.Verified
                && line.DelistedOn == null
                && line.MarketIdentifierCode == mic
                && line.Security.Isin == isin
            )
            .Select(line => new { line.TradingCurrency, line.QuoteUnitMultiplier })
            .Distinct()
            .ToListAsync(cancellationToken);
        return units is [var unit] ? UnitOf(unit.TradingCurrency, unit.QuoteUnitMultiplier) : null;
    }

    // A line's unit as the token that states it; null when a venue does not state it by its currency code.
    private static string UnitOf(string currency, decimal? multiplier) =>
        EquityQuotationUnits.Matches(currency, currency, multiplier) ? currency : null;

    // Whether a share the market never listed would stand beside another active share of its issuer there that its notice
    // does not name too. Which of the two presents the company, and whether one replaces the other, is the list's to say.
    private static async Task<bool> SecondShare(
        EquityListingRepository listings,
        EquityMarket market,
        NasdaqNordicNoticeEvent stated,
        string lei,
        IReadOnlyCollection<string> relatedIsins,
        CancellationToken cancellationToken
    )
    {
        var codes = market.MarketIdentifierCodes.ToArray();
        var onMarket = listings.GetAll().Where(line => codes.Contains(line.MarketIdentifierCode));
        if (await onMarket.AnyAsync(line => line.Security.Isin == stated.Isin, cancellationToken))
            return false;
        var together = stated.StatedIsins.ToArray();
        var byLei = InternationalSecurityIdentifiers.IsValidLei(lei);
        return await onMarket.AnyAsync(
            line =>
                line.Active
                && !together.Contains(line.Security.Isin)
                && (
                    byLei && line.Security.Issuer.LegalEntityIdentifier == lei
                    || relatedIsins.Contains(line.Security.Isin)
                ),
            cancellationToken
        );
    }

    // The third letter of a share's ISO 10962 class is its voting right: paid subscription shares are filed without one (N)
    // and units with none stated (X), both with the day they end.
    private static bool IsTemporary(FirdsInstrumentRecord line) =>
        line.TerminationDate != null && line.Cfi is { Length: 6 } cfi && cfi[2] is 'N' or 'X';

    private static DateTime EndOf(FirdsInstrumentRecord row) =>
        (row.TerminationDate, row.RemovedAt) switch
        {
            ({ } terminated, { } removed) => terminated < removed ? terminated : removed,
            ({ } terminated, null) => terminated,
            (null, { } removed) => removed,
            _ => DateTime.MaxValue,
        };

    private static string Doing(NordicNoticeStep step) =>
        step switch
        {
            NordicNoticeStep.Arrival => "joining",
            NordicNoticeStep.IsinChange => "taking its ISIN on",
            NordicNoticeStep.SymbolChange => "taking its symbol on",
            _ => "leaving",
        };

    private static NasdaqNordicCategory Other(NasdaqNordicCategory board) =>
        board == NasdaqNordicCategory.MainMarket
            ? NasdaqNordicCategory.FirstNorth
            : NasdaqNordicCategory.MainMarket;

    private static object Evidence(NordicNoticeClaim claim) =>
        new
        {
            Notice = claim.Notice.Address.ToString(),
            claim.Notice.PublishedAt,
            Stated = NordicNoticeArchive.Facts(claim.Event),
        };

    private sealed record Pass(
        EquityMarket Market,
        NasdaqNordicMarket Nasdaq,
        DateTime Now,
        DateTime RefreshedAt,
        IReadOnlyCollection<NordicNoticeClaim> Standing,
        // The claims still to be followed: the one governing each board now and those to come.
        IReadOnlyCollection<NordicNoticeClaim> Open
    )
    {
        public NordicNoticePassResult Result { get; } = new();
    }

    private sealed record EndedLine(
        string Isin,
        string Mic,
        string Ticker,
        string Key,
        IReadOnlyCollection<string> Issuers,
        IReadOnlyList<object> Rows
    );

    // A verified line a change speaks of; its unit is null when it is not one a venue states by a currency code.
    private sealed record HeldLine(string Ticker, string Unit);
}
