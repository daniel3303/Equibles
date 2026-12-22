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
                $"{claim.Isin} {(claim.Arrives ? "joining" : "leaving")} {nasdaq.NoticeName(claim.Board)}",
                claim.Notice.Address.ToString(),
                claim.Held != null
                    ? _ => Task.FromResult(claim.Held)
                    : token =>
                        claim.Arrives ? Admit(pass, claim, token) : Leave(pass, claim, token),
                stoppingToken
            );
        }
        pass.Result.Pending.AddRange(
            coming.Select(claim =>
                $"{claim.Isin} {(claim.Arrives ? "joins" : "leaves")} {nasdaq.NoticeName(claim.Board)} at {claim.EffectiveAt:u}"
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
        var (market, stated, now) = (pass.Market, claim.Event, pass.Now);
        var mic = pass.Nasdaq.MarketIdentifierCode(claim.Board);
        var symbol = EquityMarketDirectorySymbol.Normalize(stated.Symbol);
        if (symbol == null)
            return "its symbol is outside the listing contract";
        EquityMarketDirectoryRow row;
        EquityMarketDirectoryAdmission admission;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            if (await Stands(listings, stated.Isin, mic, cancellationToken))
                return null;
            var currency = stated.TradingCurrency ?? await LeftUnit(pass, claim, cancellationToken);
            if (!EquityQuotationUnits.TryResolve(currency, out _, out _))
                return "neither the notice nor a verified line it leaves states its quotation unit";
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
            if (await SecondShare(listings, market, stated.Isin, firds.Lei, [], cancellationToken))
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
                await SecondShare(
                    listings,
                    market,
                    stated.Isin,
                    input.LegalEntityIdentifier,
                    input.RelatedIsins,
                    cancellationToken
                )
            )
                return "its issuer already has another share on the market";
            input.RejoinsWithdrawnLine = true;
            await scope
                .ServiceProvider.GetRequiredService<EquityDirectoryIdentityImporter>()
                .ImportListing(input, cancellationToken);
            if (!await Stands(listings, stated.Isin, mic, cancellationToken))
                return "its line is stored but not verified";
        }
        pass.Result.Admitted++;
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

    // The board's listed lines whose every register row there ended since the last good list. A row can end months after its
    // share moved, so the other board's rows never count. A share a notice still brings to the other board is the move's.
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
        var moving = pass
            .Open.Where(claim => claim.Arrives && claim.Board != board)
            .Select(claim => claim.Isin)
            .ToHashSet(StringComparer.Ordinal);
        var ended = await Ended(
            scope.ServiceProvider,
            pass,
            board,
            lines.Select(line => line.Isin).Where(isin => !moving.Contains(isin)).ToList(),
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
                    pass.Standing.Where(claim => claim.Arrives && claim.Board == board)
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

    // The unit of the verified line a move leaves, written as the token that states it; null when no such line exists or
    // its unit is not one a venue states by its currency code.
    private async Task<string> LeftUnit(
        Pass pass,
        NordicNoticeClaim claim,
        CancellationToken cancellationToken
    )
    {
        if (claim.Event.FromBoard is not { } left)
            return null;
        var mic = pass.Nasdaq.MarketIdentifierCode(left);
        await using var scope = scopeFactory.CreateAsyncScope();
        // Withdrawn lines count: the register can end the old line before the new one is admitted.
        var units = await scope
            .ServiceProvider.GetRequiredService<EquityListingRepository>()
            .GetAll()
            .Where(line =>
                line.IdentityState == EquityIdentityState.Verified
                && line.DelistedOn == null
                && line.MarketIdentifierCode == mic
                && line.Security.Isin == claim.Isin
            )
            .Select(line => new { line.TradingCurrency, line.QuoteUnitMultiplier })
            .Distinct()
            .ToListAsync(cancellationToken);
        return
            units is [var unit]
            && EquityQuotationUnits.Matches(
                unit.TradingCurrency,
                unit.TradingCurrency,
                unit.QuoteUnitMultiplier
            )
            ? unit.TradingCurrency
            : null;
    }

    // Whether a share the market never listed would stand beside another active share of its issuer there. Which of the two
    // presents the company, and whether one replaces the other, is the list's to say.
    private static async Task<bool> SecondShare(
        EquityListingRepository listings,
        EquityMarket market,
        string isin,
        string lei,
        IReadOnlyCollection<string> relatedIsins,
        CancellationToken cancellationToken
    )
    {
        var codes = market.MarketIdentifierCodes.ToArray();
        var onMarket = listings.GetAll().Where(line => codes.Contains(line.MarketIdentifierCode));
        if (await onMarket.AnyAsync(line => line.Security.Isin == isin, cancellationToken))
            return false;
        var byLei = InternationalSecurityIdentifiers.IsValidLei(lei);
        return await onMarket.AnyAsync(
            line =>
                line.Active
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
        IReadOnlyList<object> Rows
    );
}
