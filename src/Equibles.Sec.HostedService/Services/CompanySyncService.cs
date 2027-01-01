using System.Collections.Concurrent;
using System.Data;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.Websites;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Messaging.Contracts.CommonStocks;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService.Services;

public class CompanySyncService : ICompanySyncService
{
    // CIK → when its website lookup last came back blank. SEC's submissions
    // metadata leaves the website field empty for most companies and the scrape
    // cycle repeats every ~15s, so without this memo every blank-website company
    // costs one full EDGAR metadata request per cycle, forever — thousands of
    // requests through the shared rate-limit budget that all return blank again.
    // Static because the service is resolved per cycle; the recheck interval
    // keeps a company that later publishes a website eligible for a refill.
    private static readonly ConcurrentDictionary<string, DateTime> BlankWebsiteCheckedAt = new();
    private static readonly TimeSpan BlankWebsiteRecheckInterval = TimeSpan.FromDays(7);

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ISecEdgarClient _secEdgarClient;
    private readonly WorkerOptions _workerOptions;
    private readonly ILogger<CompanySyncService> _logger;
    private readonly ErrorReporter _errorReporter;
    private readonly IBus _bus;
    private readonly IReadOnlyList<ISecCompanyTickerSuppression> _tickerSuppressions;
    private CancellationToken _syncCancellationToken;

    public CompanySyncService(
        IServiceScopeFactory serviceScopeFactory,
        ISecEdgarClient secEdgarClient,
        IOptions<WorkerOptions> workerOptions,
        ILogger<CompanySyncService> logger,
        ErrorReporter errorReporter,
        IBus bus,
        IEnumerable<ISecCompanyTickerSuppression> tickerSuppressions = null
    )
    {
        _serviceScopeFactory = serviceScopeFactory;
        _secEdgarClient = secEdgarClient;
        _workerOptions = workerOptions.Value;
        _logger = logger;
        _errorReporter = errorReporter;
        _bus = bus;
        _tickerSuppressions = tickerSuppressions?.ToList() ?? [];
    }

    public async Task SyncCompaniesFromSecApi(CancellationToken cancellationToken = default)
    {
        _syncCancellationToken = cancellationToken;
        try
        {
            _logger.LogInformation("Syncing companies from SEC Edgar API...");

            var secCompanies = await _secEdgarClient.GetActiveCompanies();
            _logger.LogInformation(
                "Retrieved {CompanyCount} companies from SEC API",
                secCompanies.Count
            );

            await MaintainFiledEvidence(secCompanies, cancellationToken);
            secCompanies.AddRange(await AdmitOnListingEvidence(cancellationToken));

            if (_workerOptions.TickersToSync?.Count > 0)
            {
                secCompanies = secCompanies
                    .Where(c =>
                        c.Tickers.Any(ticker => _workerOptions.TickersToSync.Contains(ticker))
                    )
                    .ToList();
                _logger.LogInformation(
                    "Filtered to {CompanyCount} companies based on configured tickers",
                    secCompanies.Count
                );
            }

            using var listingSync = await CommonStockListingSyncLock.Acquire();
            using var scope = _serviceScopeFactory.CreateScope();
            var state = await BuildSyncState(secCompanies, scope, cancellationToken);
            await DropFilingSuffixesFromDepartedRegistrants(state);
            await ClearTickerPlaceholders(state);

            foreach (var secCompany in secCompanies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var canonicalCik = CikNormalizer.Canonicalize(secCompany.Cik);
                if (canonicalCik == null)
                {
                    _logger.LogWarning(
                        "Company {CompanyName} has an invalid CIK {Cik}, skipping",
                        secCompany.Name,
                        secCompany.Cik
                    );
                    continue;
                }

                if (state.SecondaryCikToParent.TryGetValue(canonicalCik, out EquityIssuer parent))
                {
                    _logger.LogDebug(
                        "Skipping subsidiary CIK {Cik} ({Name}) — already attached to parent {ParentTicker} (CIK: {ParentCik})",
                        secCompany.Cik,
                        secCompany.Name,
                        UsEquityDirectory.MainLine(parent)?.Ticker,
                        parent.Cik
                    );
                    continue;
                }

                var normalizedTickers = secCompany
                    .Tickers.Select(TickerNormalizer.NormalizeListed)
                    .Where(ticker => ticker != null)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                Guid? ownerId = state.IssuerIdByCik.TryGetValue(canonicalCik, out var knownOwnerId)
                    ? knownOwnerId
                    : null;
                var kept = await WithoutGivenUpTickers(
                    ownerId,
                    normalizedTickers,
                    state,
                    cancellationToken
                );
                if (kept.Count == 0 && normalizedTickers.Count > 0)
                {
                    _logger.LogInformation(
                        "CIK {Cik} lists only symbols its ended fund series gave up; its listings stay as they are",
                        secCompany.Cik
                    );
                    continue;
                }
                state.EligibleTickersByCik[canonicalCik] = kept;
                kept = WithoutSuppressedTickers(ownerId, kept, state.SuppressedClaims);
                if (kept.Count == 0 && normalizedTickers.Count > 0)
                {
                    _logger.LogInformation(
                        "CIK {Cik} lists only suppressed symbols; skipping directory claim sync",
                        secCompany.Cik
                    );
                    continue;
                }
                normalizedTickers = kept;
                var primaryTicker = ChoosePrimaryTicker(canonicalCik, normalizedTickers, state);
                if (string.IsNullOrEmpty(primaryTicker))
                {
                    _logger.LogWarning(
                        "Company {CompanyName} (CIK: {Cik}) has no tickers, skipping",
                        secCompany.Name,
                        secCompany.Cik
                    );
                    continue;
                }

                var secondaryTickers = normalizedTickers
                    .Where(ticker =>
                        !string.Equals(ticker, primaryTicker, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToList();
                secondaryTickers = await WithoutYieldedTickers(
                    secCompany,
                    state.IssuerIdByCik.TryGetValue(canonicalCik, out var issuerId)
                        ? issuerId
                        : null,
                    secondaryTickers,
                    state
                );

                if (state.ExistingCiks.Contains(canonicalCik))
                {
                    await UpdateExistingStock(secCompany, primaryTicker, secondaryTickers, state);
                }
                else
                {
                    // Only a primary-ticker collision requires the replace/skip branch —
                    // overlap with another company's secondaries is allowed by the domain.
                    if (state.ExistingPrimaryTickers.Contains(primaryTicker))
                        await ReplaceObsoleteStock(
                            secCompany,
                            primaryTicker,
                            secondaryTickers,
                            state
                        );
                    else
                        await CreateNewStock(secCompany, primaryTicker, secondaryTickers, state);
                }
            }

            await WithdrawYieldedDepartedClaims(state);
            await WithdrawSuppressedClaims(state, cancellationToken);
            await ReleaseAdoptedPredecessorIdentities(state, scope.ServiceProvider);

            _logger.LogInformation("Company synchronization completed successfully");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while syncing companies from SEC API");
            throw;
        }
        finally
        {
            _syncCancellationToken = CancellationToken.None;
        }
    }

    // Runs on the whole directory, before a configured ticker filter narrows it. Each step fails on
    // its own: neither the dated directory spans nor the re-stamped filed types may stop the sync.
    private async Task MaintainFiledEvidence(
        List<CompanyInfo> secCompanies,
        CancellationToken cancellationToken
    )
    {
        using var scope = _serviceScopeFactory.CreateScope();
        try
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var recorded = await SecTickerDirectoryLedger.Record(
                dbContext,
                secCompanies,
                DateOnly.FromDateTime(DateTime.UtcNow)
            );
            _logger.LogInformation("Recorded {Count} SEC ticker directory observations", recorded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error recording the SEC ticker directory");
            await ReportError(
                "CompanySync.RecordTickerDirectory",
                ex,
                $"companies: {secCompanies.Count}"
            );
        }

        try
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var restamped = await RegistrationTypeRestamp.Apply(dbContext);
            if (restamped > 0)
                _logger.LogInformation(
                    "Re-stamped the filed registration type of {Count} securities",
                    restamped
                );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error re-stamping filed registration types");
            await ReportError("CompanySync.RestampRegistrationTypes", ex, "");
        }
    }

    // SEC's directory can show a newly listed registrant with a blank exchange for days after it
    // starts trading; those rows are admitted only on filed listing evidence (SecListingEvidence).
    // A failure here admits nobody and never stops the sync.
    private async Task<List<CompanyInfo>> AdmitOnListingEvidence(
        CancellationToken cancellationToken
    )
    {
        try
        {
            var unlisted = await _secEdgarClient.GetUnlistedTickerRegistrants() ?? [];
            if (_workerOptions.TickersToSync?.Count > 0)
                unlisted = unlisted
                    .Where(c =>
                        c.Tickers.Any(ticker => _workerOptions.TickersToSync.Contains(ticker))
                    )
                    .ToList();
            if (unlisted.Count == 0)
                return [];

            using var scope = _serviceScopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var admitted = await SecListingAdmission.Admit(
                dbContext,
                _secEdgarClient,
                unlisted,
                DateTime.UtcNow,
                _logger,
                cancellationToken
            );
            _logger.LogInformation(
                "Admitted {Admitted} of {Unlisted} blank-exchange SEC registrants on listing evidence",
                admitted.Count,
                unlisted.Count
            );
            return admitted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error admitting blank-exchange SEC registrants");
            await ReportError("CompanySync.AdmitOnListingEvidence", ex, "");
            return [];
        }
    }

    // A registrant SEC no longer lists keeps the name the sync last gave it, so the filing-suffix rule
    // reaches it here. Only the suffix goes: re-casing a name another source wrote is not this pass's call.
    private async Task DropFilingSuffixesFromDepartedRegistrants(StockSyncState state)
    {
        var renamed = 0;
        foreach (var stock in state.DepartedRegistrants)
        {
            var name = CompanyNameCasing.WithoutFilingSuffixes(stock.Name);
            if (name == stock.Name)
                continue;
            stock.Name = name;
            renamed++;
        }
        if (renamed == 0)
            return;
        await state.CommonStockRepository.SaveChanges();
        _logger.LogInformation(
            "Dropped SEC filing suffixes from {Count} registrants SEC no longer lists",
            renamed
        );
    }

    // Older rows hold their SEC tickers as the description, which every profile showed as the company's own text. The
    // SEC tickers file has no description and issuer search matches every directory symbol, so each sync clears them,
    // a departed registrant's and one an older release wrote included.
    private async Task ClearTickerPlaceholders(StockSyncState state)
    {
        var placeholders = state
            .ExistingStocks.Concat(state.DepartedRegistrants)
            .Where(stock =>
                stock.Description?.StartsWith(TickerPlaceholderPrefix, StringComparison.Ordinal)
                == true
            )
            .ToList();
        foreach (var stock in placeholders)
        {
            stock.Description = null;
        }
        var cleared = placeholders.Count;
        if (cleared == 0)
            return;
        await state.CommonStockRepository.SaveChanges();
        _logger.LogInformation(
            "Cleared the SEC ticker placeholder from {Count} issuer descriptions",
            cleared
        );
    }

    // SEC's company directory keeps a closed fund's ticker for months, so a symbol the issuer's own
    // ended series gave up (EndedFundSeries.LoadHomes) is never adopted, presented or reactivated
    // here. A listing of it still trading is left to the reference sync, which holds it while it
    // trades; the symbol returns once the series files again.
    private static async Task<List<string>> WithoutGivenUpTickers(
        Guid? issuerId,
        List<string> tickers,
        StockSyncState state,
        CancellationToken cancellationToken
    )
    {
        if (issuerId == null || tickers.Count == 0)
            return tickers;
        if (state.GivenUpTickers == null)
        {
            var ended = await EndedFundSeries.Load(state.DbContext, cancellationToken);
            state.GivenUpTickers = (
                await EndedFundSeries.LoadHomes(state.DbContext, ended, cancellationToken)
            )
                .GroupBy(home => home.IssuerId)
                .ToDictionary(
                    homes => homes.Key,
                    homes => homes.Select(home => home.Ticker).ToHashSet(StringComparer.Ordinal)
                );
        }
        if (!state.GivenUpTickers.TryGetValue(issuerId.Value, out var givenUp))
            return tickers;
        var trading = (
            state.ExistingStocks.FirstOrDefault(stock => stock.Id == issuerId)?.Securities ?? []
        )
            .SelectMany(security => security.Listings)
            .Where(listing =>
                listing.MarketCountryCode == "US" && listing.Active && listing.DelistedOn == null
            )
            .Select(listing => TickerNormalizer.NormalizeDashListed(listing.Ticker))
            .Where(ticker => ticker != null)
            .ToHashSet(StringComparer.Ordinal);
        return
        [
            .. tickers.Where(ticker =>
                TickerNormalizer.NormalizeDashListed(ticker) is not { } symbol
                || !givenUp.Contains(symbol)
                || trading.Contains(symbol)
            ),
        ];
    }

    private async Task<HashSet<(Guid EquityIssuerId, string Ticker)>> LoadSuppressedClaims(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var suppressed = new HashSet<(Guid EquityIssuerId, string Ticker)>();
        foreach (var policy in _tickerSuppressions)
        {
            var claims = await policy.GetSuppressedClaims(dbContext, cancellationToken);
            if (claims == null)
                continue;
            foreach (var claim in claims)
            {
                if (
                    claim.EquityIssuerId != Guid.Empty
                    && TickerNormalizer.NormalizeDashListed(claim.Ticker) is { } symbol
                )
                    suppressed.Add((claim.EquityIssuerId, symbol));
            }
        }
        return suppressed;
    }

    private static bool IsSuppressed(
        IReadOnlySet<(Guid EquityIssuerId, string Ticker)> suppressed,
        Guid issuerId,
        string ticker
    ) =>
        suppressed.Count > 0
        && TickerNormalizer.NormalizeDashListed(ticker) is { } symbol
        && suppressed.Contains((issuerId, symbol));

    private static List<string> WithoutSuppressedTickers(
        Guid? issuerId,
        List<string> tickers,
        IReadOnlySet<(Guid EquityIssuerId, string Ticker)> suppressed
    ) =>
        issuerId is not { } id || tickers.Count == 0 || suppressed.Count == 0
            ? tickers
            : [.. tickers.Where(ticker => !IsSuppressed(suppressed, id, ticker))];

    private static string ChoosePrimaryTicker(
        string canonicalCik,
        IReadOnlyList<string> tickers,
        StockSyncState state
    )
    {
        var primaryTicker = UsPresentationTicker.Choose(
            tickers,
            canonicalCik != null
                ? state.FiledSecurityTypesByCik.GetValueOrDefault(canonicalCik)
                : null
        );
        // A filed-type override never contests another issuer's primary: SEC order then stands.
        var secOrderTicker = UsPresentationTicker.Choose(tickers, null);
        if (
            primaryTicker != secOrderTicker
            && state.PrimaryTickerToStock.TryGetValue(primaryTicker, out var holder)
            && CikNormalizer.Canonicalize(holder.Cik) != canonicalCik
        )
            primaryTicker = secOrderTicker;
        return primaryTicker;
    }

    // SEC's directory may list a symbol another issuer's active listing holds; the claimant keeps it
    // unless the covers give it to the other (ContestedTickerYield).
    private async Task<List<string>> WithoutYieldedTickers(
        CompanyInfo secCompany,
        Guid? issuerId,
        List<string> tickers,
        StockSyncState state
    )
    {
        var kept = new List<string>();
        foreach (var ticker in tickers)
        {
            if (await YieldsContestedTicker(issuerId, ticker, state))
            {
                _logger.LogInformation(
                    "CIK {Cik} leaves {Ticker} to another issuer's listing: its own covers do not register that symbol",
                    secCompany.Cik,
                    ticker
                );
                continue;
            }
            kept.Add(ticker);
        }
        return kept;
    }

    // A registrant SEC no longer lists keeps its directory claims, since nothing re-reads them, so a
    // symbol it shares with another issuer's active listing is withdrawn here when the covers give it to
    // the other. Its identity and price history stay; no delisting date is invented.
    private async Task WithdrawYieldedDepartedClaims(StockSyncState state)
    {
        foreach (var stock in state.DepartedRegistrants)
        {
            var claims = stock
                .Securities.SelectMany(security => security.Listings)
                .Where(listing => IsWithdrawableClaim(stock, listing))
                .Select(listing => (listing.Id, listing.Ticker))
                .ToList();
            foreach (var (listingId, ticker) in claims)
            {
                if (!await YieldsContestedTicker(stock.Id, ticker, state))
                    continue;
                if (!await WithdrawClaim(stock.Id, listingId, state))
                    continue;
                _logger.LogInformation(
                    "Withdrew {Ticker} from CIK {Cik}, which SEC no longer lists: another issuer's cover registers it",
                    ticker,
                    stock.Cik
                );
            }
        }
    }

    // Host evidence can suppress a symbol claim whether SEC still lists the registrant or not.
    // Revalidated under the directory-write lock; reference-listed lines stay untouched.
    private async Task WithdrawSuppressedClaims(
        StockSyncState state,
        CancellationToken cancellationToken
    )
    {
        if (_tickerSuppressions.Count == 0 || state.SuppressedClaims.Count == 0)
            return;
        var suppressedIssuers = state
            .SuppressedClaims.Select(claim => claim.EquityIssuerId)
            .ToHashSet();
        var candidates = state
            .AllExistingStocks.Concat(state.ExistingStocks)
            .Concat(state.DepartedRegistrants)
            .DistinctBy(stock => stock.Id)
            .Where(stock => suppressedIssuers.Contains(stock.Id))
            .ToList();

        foreach (var stock in candidates)
        {
            var claims = stock
                .Securities.SelectMany(security => security.Listings)
                .Where(listing =>
                    IsWithdrawableClaim(stock, listing)
                    && IsSuppressed(state.SuppressedClaims, stock.Id, listing.Ticker)
                )
                .Select(listing => (listing.Id, listing.Ticker))
                .ToList();
            foreach (var (listingId, ticker) in claims)
            {
                if (!await WithdrawSuppressedClaim(stock.Id, listingId, state, cancellationToken))
                    continue;
                _logger.LogInformation(
                    "Withdrew suppressed SEC directory claim {Ticker} from issuer {IssuerId} (CIK: {Cik})",
                    ticker,
                    stock.Id,
                    stock.Cik
                );
            }
        }
    }

    private async Task<bool> WithdrawSuppressedClaim(
        Guid issuerId,
        Guid listingId,
        StockSyncState state,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await state.CommonStockRepository.BeginDirectoryIdentityWrite(
            cancellationToken
        );
        var locked = await state.CommonStockRepository.GetForUpdate(issuerId, cancellationToken);
        var listing = locked
            ?.Securities.SelectMany(security => security.Listings)
            .FirstOrDefault(candidate => candidate.Id == listingId);
        if (listing == null || !IsWithdrawableClaim(locked, listing))
            return false;
        var suppressedUnderLock = await LoadSuppressedClaims(state.DbContext, cancellationToken);
        state.SuppressedClaims = suppressedUnderLock;
        if (!IsSuppressed(suppressedUnderLock, locked.Id, listing.Ticker))
            return false;

        var withdrawnTicker = listing.Ticker;
        var (_, wasMainUsLine, survivingPrimaryTicker) = await WithdrawDirectoryListing(
            locked,
            listing,
            suppressedUnderLock,
            state,
            cancellationToken
        );
        await state.CommonStockRepository.SaveChanges();
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);

        if (wasMainUsLine)
        {
            if (
                state.PrimaryTickerToStock.TryGetValue(withdrawnTicker, out var mapped)
                && mapped.Id == locked.Id
            )
            {
                state.PrimaryTickerToStock.Remove(withdrawnTicker);
                state.ExistingPrimaryTickers.Remove(withdrawnTicker);
            }
            if (survivingPrimaryTicker != null)
            {
                state.ExistingPrimaryTickers.Add(survivingPrimaryTicker);
                state.PrimaryTickerToStock[survivingPrimaryTicker] = locked;
            }
        }
        return true;
    }

    private static bool IsWithdrawableClaim(EquityIssuer issuer, EquityListing listing) =>
        listing.MarketCountryCode == "US"
        && listing.Active
        && !listing.IsReferenceListed
        && (listing.IsDirectoryListed || listing.Id == UsEquityDirectory.MainLine(issuer)?.Id);

    private static void DeactivateDirectoryClaim(EquityListing listing)
    {
        listing.IsDirectoryListed = false;
        listing.Active = false;
        listing.PriceHistoryBackfilled = false;
        listing.HistoricalPriceBackfillAttemptedAt = null;
    }

    private static async Task<(
        bool Changed,
        bool WasMainUsLine,
        string SurvivingPrimaryTicker
    )> WithdrawDirectoryListing(
        EquityIssuer issuer,
        EquityListing listing,
        IReadOnlySet<(Guid EquityIssuerId, string Ticker)> suppressed,
        StockSyncState state,
        CancellationToken cancellationToken
    )
    {
        var changed =
            listing.IsDirectoryListed
            || listing.Active
            || listing.PriceHistoryBackfilled
            || listing.HistoricalPriceBackfillAttemptedAt != null;
        var wasMainUsLine =
            issuer.Presentation?.EquityListingId == listing.Id
            || UsEquityDirectory.MainLine(issuer)?.Id == listing.Id;
        DeactivateDirectoryClaim(listing);
        if (!wasMainUsLine || UsEquityDirectory.MainLine(issuer)?.Active == true)
            return (changed, wasMainUsLine, null);

        var survivingTicker = await ChooseSurvivingUsPrimary(
            issuer,
            listing.Id,
            suppressed,
            state,
            cancellationToken
        );
        if (survivingTicker != null)
        {
            UsEquityDirectory.SelectPrimary(issuer, survivingTicker);
            changed = true;
        }
        return (changed, true, survivingTicker);
    }

    private static async Task<bool> CleanUpDeactivatedDirectoryListings(
        EquityIssuer issuer,
        IReadOnlySet<Guid> activeUsListingsBefore,
        IReadOnlySet<(Guid EquityIssuerId, string Ticker)> suppressed,
        StockSyncState state,
        CancellationToken cancellationToken
    )
    {
        var anyChanged = false;
        var withdrawnListings = issuer
            .Securities.SelectMany(security => security.Listings)
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && !listing.Active
                && !listing.IsReferenceListed
                && (
                    activeUsListingsBefore.Contains(listing.Id)
                    || IsSuppressed(suppressed, issuer.Id, listing.Ticker)
                )
            )
            .ToList();
        foreach (var listing in withdrawnListings)
        {
            var (changed, _, _) = await WithdrawDirectoryListing(
                issuer,
                listing,
                suppressed,
                state,
                cancellationToken
            );
            anyChanged |= changed;
        }
        return anyChanged;
    }

    private static async Task<string> ChooseSurvivingUsPrimary(
        EquityIssuer issuer,
        Guid excludedListingId,
        IReadOnlySet<(Guid EquityIssuerId, string Ticker)> suppressed,
        StockSyncState state,
        CancellationToken cancellationToken
    )
    {
        var candidates = issuer
            .Securities.SelectMany(security => security.Listings)
            .Where(candidate =>
                candidate.Id != excludedListingId
                && candidate.MarketCountryCode == "US"
                && candidate.Active
                && (candidate.IsReferenceListed || candidate.IsDirectoryListed)
                && !string.IsNullOrWhiteSpace(candidate.Ticker)
                && !(
                    !candidate.IsReferenceListed
                    && IsSuppressed(suppressed, issuer.Id, candidate.Ticker)
                )
            )
            .ToList();
        if (candidates.Count == 0)
            return null;

        if (state.DbContext != null)
        {
            var candidateUpperTickers = candidates
                .Select(candidate => candidate.Ticker.ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var claimedElsewhere = (
                await state
                    .DbContext.Set<EquityListing>()
                    .AsNoTracking()
                    .Where(other =>
                        other.MarketCountryCode == "US"
                        && other.Active
                        && other.Security.EquityIssuerId != issuer.Id
                        && (
                            other.IsDirectoryListed
                            || other.IsReferenceListed
                            || other.Presentation != null
                        )
                        && other.Ticker != null
                        && candidateUpperTickers.Contains(other.Ticker.ToUpper())
                    )
                    .Select(other => other.Ticker)
                    .ToListAsync(cancellationToken)
            ).ToHashSet(StringComparer.OrdinalIgnoreCase);
            candidates = candidates
                .Where(candidate => !claimedElsewhere.Contains(candidate.Ticker))
                .ToList();
            if (candidates.Count == 0)
                return null;
        }

        // Reference-listed lines outrank directory-only claims; within the tier, filed security
        // classifications pick common shares ahead of warrants/units over deterministic symbol order.
        var preferredTier = candidates.Any(candidate => candidate.IsReferenceListed)
            ? candidates.Where(candidate => candidate.IsReferenceListed)
            : candidates;
        var orderedTickers = preferredTier
            .Select(candidate => candidate.Ticker)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(ticker => ticker, StringComparer.Ordinal)
            .ToList();
        var canonicalCik = CikNormalizer.Canonicalize(issuer.Cik);
        var filedTypes =
            canonicalCik != null
                ? state.FiledSecurityTypesByCik.GetValueOrDefault(canonicalCik)
                : null;
        return UsPresentationTicker.Choose(orderedTickers, filedTypes) ?? orderedTickers[0];
    }

    private static async Task<bool> WithdrawClaim(
        Guid issuerId,
        Guid listingId,
        StockSyncState state
    )
    {
        await using var transaction =
            await state.CommonStockRepository.BeginDirectoryIdentityWrite();
        var locked = await state.CommonStockRepository.GetForUpdate(issuerId);
        var listing = locked
            ?.Securities.SelectMany(security => security.Listings)
            .FirstOrDefault(candidate => candidate.Id == listingId);
        if (listing == null || !IsWithdrawableClaim(locked, listing))
            return false;
        DeactivateDirectoryClaim(listing);
        await state.CommonStockRepository.SaveChanges();
        if (transaction != null)
            await transaction.CommitAsync();
        return true;
    }

    private static async Task<bool> YieldsContestedTicker(
        Guid? claimantId,
        string ticker,
        StockSyncState state
    )
    {
        var key = TickerNormalizer.NormalizeDashListed(ticker);
        if (key == null || !state.UsClaimants.TryGetValue(key, out var claimants))
            return false;
        var otherHolders = new List<IReadOnlyCollection<RegisteredSymbol>>();
        foreach (var holderId in claimants.Where(holder => holder != claimantId))
            otherHolders.Add(await RegisteredSymbols(holderId, state));
        if (otherHolders.Count == 0)
            return false;
        List<RegisteredSymbol> own = claimantId is { } claimant
            ? await RegisteredSymbols(claimant, state)
            : [];
        return ContestedTickerYield.Yields(ticker, own, otherHolders);
    }

    private static async Task<List<RegisteredSymbol>> RegisteredSymbols(
        Guid issuerId,
        StockSyncState state
    )
    {
        if (state.RegisteredSymbolsByIssuer.TryGetValue(issuerId, out var cached))
            return cached;
        var rows = await state
            .DbContext.Set<IssuerSecurityRegistration>()
            .AsNoTracking()
            .Where(row => row.EquityIssuerId == issuerId)
            .Select(row => new
            {
                row.TradingSymbol,
                row.Title,
                row.FiledDate,
            })
            .ToListAsync();
        var symbols = rows.Select(row => new RegisteredSymbol(
                TickerNormalizer.NormalizeIdentity(row.TradingSymbol),
                row.Title,
                row.FiledDate
            ))
            .Where(row => row.Symbol != null)
            .ToList();
        state.RegisteredSymbolsByIssuer[issuerId] = symbols;
        return symbols;
    }

    private async Task<StockSyncState> BuildSyncState(
        List<CompanyInfo> secCompanies,
        IServiceScope scope,
        CancellationToken cancellationToken = default
    )
    {
        EquityIssuerRepository commonStockRepository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        EquityIdentityManager commonStockManager =
            scope.ServiceProvider.GetRequiredService<EquityIdentityManager>();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var secCiks = secCompanies
            .Select(company => CikNormalizer.Canonicalize(company.Cik))
            .Where(cik => cik != null)
            .ToHashSet(StringComparer.Ordinal);

        // Load every existing stock so we can detect subsidiaries already attached
        // as SecondaryCiks on prior syncs. We can't filter by SEC CIKs alone because
        // the subsidiary's CIK won't match any incoming primary CIK — it lives only
        // inside another stock's SecondaryCiks list.
        var allExistingStocks = await commonStockRepository.GetAll().ToListAsync();
        var existingStocks = allExistingStocks
            .Where(stock => secCiks.Contains(CikNormalizer.Canonicalize(stock.Cik)))
            .ToList();
        var departedRegistrants = allExistingStocks
            .Where(stock =>
                CikNormalizer.Canonicalize(stock.Cik) is { } cik && !secCiks.Contains(cik)
            )
            .ToList();
        var existingCiks = existingStocks
            .Select(stock => CikNormalizer.Canonicalize(stock.Cik))
            .Where(cik => cik != null)
            .ToHashSet(StringComparer.Ordinal);

        // Build the ticker → stock lookup over every row so ReplaceObsoleteStock can find
        // a ticker holder whose own CIK dropped out of SEC's feed but who still owns the
        // primary ticker our incoming company wants. Case-insensitive to match
        // ExistingPrimaryTickers (a casing mismatch made the holder unfindable, wedging
        // the incoming company forever), and last-wins so a duplicate-ticker data
        // anomaly can't throw and abort every future sync cycle.
        var primaryTickerToStock = new Dictionary<string, EquityIssuer>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (
            EquityIssuer stock in allExistingStocks.Where(stock =>
                UsEquityDirectory.MainLine(stock) is { MarketCountryCode: "US", Active: true }
            )
        )
        {
            primaryTickerToStock[UsEquityDirectory.MainLine(stock).Ticker] = stock;
        }

        var secondaryCikToParent = BuildSecondaryCikToParent(
            allExistingStocks
                .Where(stock =>
                    UsEquityDirectory.MainLine(stock) is { MarketCountryCode: "US", Active: true }
                )
                .ToList()
        );

        var existingPrimaryTickers = (
            await commonStockRepository.GetUsPrimaryTickers().ToListAsync()
        ).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var filedSecurityTypesByCik = await LoadFiledSecurityTypes(dbContext);

        var issuerIdByCik = existingStocks
            .Select(stock => (Cik: CikNormalizer.Canonicalize(stock.Cik), stock.Id))
            .Where(pair => pair.Cik != null)
            .DistinctBy(pair => pair.Cik)
            .ToDictionary(pair => pair.Cik, pair => pair.Id, StringComparer.Ordinal);
        var usClaimants = allExistingStocks
            .SelectMany(stock =>
                stock
                    .Securities.SelectMany(security => security.Listings)
                    .Where(listing =>
                        listing.MarketCountryCode == "US"
                        && listing.Active
                        && (
                            listing.IsDirectoryListed
                            || listing.IsReferenceListed
                            || listing.Id == UsEquityDirectory.MainLine(stock)?.Id
                        )
                    )
                    .Select(listing =>
                        (
                            Key: TickerNormalizer.NormalizeDashListed(listing.Ticker),
                            IssuerId: stock.Id
                        )
                    )
            )
            .Where(claim => claim.Key != null)
            .GroupBy(claim => claim.Key, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(claim => claim.IssuerId).ToHashSet(),
                StringComparer.Ordinal
            );

        var coverNameChanges = await LoadCoverNameChanges(dbContext);
        var suppressedClaims =
            _tickerSuppressions.Count > 0
                ? await LoadSuppressedClaims(dbContext, cancellationToken)
                : [];

        return new StockSyncState
        {
            CancellationToken = cancellationToken,
            SuppressedClaims = suppressedClaims,
            AllExistingStocks = allExistingStocks,
            IssuerIdByCik = issuerIdByCik,
            UsClaimants = usClaimants,
            SecCiks = secCiks,
            ExistingStocks = existingStocks,
            DepartedRegistrants = departedRegistrants,
            ExistingCiks = existingCiks,
            ExistingPrimaryTickers = existingPrimaryTickers,
            PrimaryTickerToStock = primaryTickerToStock,
            SecondaryCikToParent = secondaryCikToParent,
            FiledSecurityTypesByCik = filedSecurityTypesByCik,
            CoverNameChangesByIssuerId = coverNameChanges,
            CommonStockRepository = commonStockRepository,
            CommonStockManager = commonStockManager,
            DbContext = dbContext,
        };
    }

    // All Form 8-K / 8-K/A cover-page renames per issuer in chronological order so chained renames
    // (A -> B -> C) resolve while SEC's directory still reports an earlier name in the chain.
    // A host or test context without the FinancialFacts module returns empty.
    private static async Task<Dictionary<Guid, List<IssuerCoverNameChange>>> LoadCoverNameChanges(
        DbContext dbContext
    )
    {
        if (dbContext.Model.FindEntityType(typeof(IssuerCoverNameChange)) == null)
            return [];
        var rows = await dbContext.Set<IssuerCoverNameChange>().AsNoTracking().ToListAsync();
        return rows.GroupBy(row => row.EquityIssuerId)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .OrderBy(row => row.EventDate)
                        .ThenBy(row => row.FiledDate)
                        .ThenBy(row => row.AccessionNumber, StringComparer.Ordinal)
                        .ToList()
            );
    }

    /// <summary>
    /// Resolves the issuer's effective display name from SEC's ticker directory plus its stored
    /// Form 8-K cover renames. Walks forward through chained renames (A -> B -> C) starting from
    /// SEC's current directory name while preventing stale rollbacks and preserving any newer
    /// unrelated directory name.
    /// </summary>
    internal static (string Name, bool FromCoverRename) ResolveEffectiveName(
        string secName,
        IReadOnlyList<IssuerCoverNameChange> coverNameChanges
    )
    {
        var normalizedSecName = NormalizeCompanyName(secName);
        if (coverNameChanges == null || coverNameChanges.Count == 0)
            return (normalizedSecName, false);
        var initialKey = CompanyNameCasing.ComparisonKey(secName);
        if (initialKey.Length == 0)
            return (normalizedSecName, false);

        var ordered = coverNameChanges
            .Where(change =>
                !CompanyNameCasing.IsCoverNamePlaceholderOrAddress(change.FormerName)
                && !CompanyNameCasing.IsCoverNamePlaceholderOrAddress(change.RegistrantName)
            )
            .OrderBy(change => change.EventDate)
            .ThenBy(change => change.FiledDate)
            .ThenBy(change => change.AccessionNumber, StringComparer.Ordinal)
            .ToList();
        if (ordered.Count == 0)
            return (normalizedSecName, false);

        var currentKey = initialKey;
        var currentName = normalizedSecName;
        var lastIndex = -1;
        var visited = new HashSet<string>(StringComparer.Ordinal) { initialKey };

        while (true)
        {
            var nextIndex = -1;
            for (var i = ordered.Count - 1; i > lastIndex; i--)
            {
                var candidate = ordered[i];
                var formerKey = CompanyNameCasing.ComparisonKey(candidate.FormerName);
                var registrantKey = CompanyNameCasing.ComparisonKey(candidate.RegistrantName);
                if (
                    formerKey.Length == 0
                    || registrantKey.Length == 0
                    || formerKey != currentKey
                    || registrantKey == currentKey
                )
                    continue;
                nextIndex = i;
                break;
            }
            if (nextIndex < 0)
                break;

            var chosen = ordered[nextIndex];
            var nextKey = CompanyNameCasing.ComparisonKey(chosen.RegistrantName);
            lastIndex = nextIndex;
            currentKey = nextKey;
            currentName = NormalizeCompanyName(chosen.RegistrantName);
            if (!visited.Add(nextKey))
                break;
        }

        if (currentKey == initialKey)
            return (normalizedSecName, false);
        return (currentName, true);
    }

    internal static (string Name, bool FromCoverRename) ResolveEffectiveName(
        string secName,
        IssuerCoverNameChange latestCoverNameChange
    ) =>
        ResolveEffectiveName(
            secName,
            latestCoverNameChange == null ? null : [latestCoverNameChange]
        );

    // Canonical CIK -> normalized filed symbol -> the issuer's own 12(b) classification.
    private static async Task<
        Dictionary<string, IReadOnlyDictionary<string, ListedSecurityType>>
    > LoadFiledSecurityTypes(DbContext dbContext)
    {
        var rows = await dbContext
            .Set<IssuerSecurityRegistration>()
            .AsNoTracking()
            .Select(row => new
            {
                row.Id,
                row.EquityIssuerId,
                row.Issuer.Cik,
                row.TradingSymbol,
                row.Title,
            })
            .ToListAsync();
        var readInFull = (
            await BareCommonTitle
                .ReadInFull(dbContext.Set<IssuerSecurityRegistration>(), dbContext)
                .Select(row => row.Id)
                .ToListAsync()
        ).ToHashSet();
        var held = await UsSecuritySymbol.Load(
            dbContext,
            rows.Where(row => readInFull.Contains(row.Id))
                .Select(row => row.EquityIssuerId)
                .Distinct()
                .ToList(),
            CancellationToken.None
        );
        // A line SEC lists under a symbol its issuer's listing has left is added on a security of its own, which makes the
        // symbol a shared one. It counts as shared already, or the presentation would move there for one sync only.
        var shared = UsSecuritySymbol.Shared(held);
        shared.UnionWith(
            held.GroupBy(symbol => (symbol.IssuerId, symbol.Symbol))
                .Where(holders => holders.All(symbol => symbol.Former))
                .Select(holders => holders.Key)
        );
        var result = new Dictionary<string, IReadOnlyDictionary<string, ListedSecurityType>>(
            StringComparer.Ordinal
        );
        foreach (var byCik in rows.GroupBy(row => CikNormalizer.Canonicalize(row.Cik)))
        {
            if (byCik.Key == null)
                continue;
            var types = new Dictionary<string, ListedSecurityType>(StringComparer.Ordinal);
            foreach (var row in byCik)
            {
                var identity = TickerNormalizer.NormalizeIdentity(row.TradingSymbol);
                if (identity != null)
                    types[identity] = StoredRegistrationTitle.Classify(
                        row.Title,
                        readInFull.Contains(row.Id)
                            && !shared.Contains((row.EquityIssuerId, identity))
                    );
            }
            result[byCik.Key] = types;
        }
        return result;
    }

    // How recent a stored bar must be for the presenting line to count as still trading.
    internal const int TradedLineWindowDays = 10;

    // SEC lists a new symbol (a second exchange line, a ticker change during its changeover) days
    // before the price provider serves it. Moving the presentation there leaves the company with
    // no price while the line it had still trades, so that line keeps the presentation until the
    // new symbol holds a stored bar. A host without the price module holds nothing.
    private static async Task<bool> HoldsPresentation(
        EquityIssuer issuer,
        EquityListing presenting,
        string candidateTicker,
        StockSyncState state
    )
    {
        if (state.DbContext.Model.FindEntityType(typeof(EquityDailyStockPrice)) == null)
            return false;
        var prices = state.DbContext.Set<EquityDailyStockPrice>().AsNoTracking();
        var candidateId = issuer
            .Securities.SelectMany(security => security.Listings)
            .Where(listing =>
                listing.MarketCountryCode == "US" && listing.Ticker == candidateTicker
            )
            .Select(listing => (Guid?)listing.Id)
            .FirstOrDefault();
        if (
            candidateId != null
            && await prices.AnyAsync(price => price.EquityListingId == candidateId)
        )
            return false;
        var tradedSince = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-TradedLineWindowDays);
        return await prices.AnyAsync(price =>
            price.EquityListingId == presenting.Id && price.Date >= tradedSince
        );
    }

    private async Task UpdateExistingStock(
        CompanyInfo secCompany,
        string primaryTicker,
        List<string> secondaryTickers,
        StockSyncState state
    )
    {
        var canonicalCik = CikNormalizer.Canonicalize(secCompany.Cik);
        var preLockChosenPrimary = primaryTicker;
        EquityIssuer existingStock = state.ExistingStocks.First(stock =>
            CikNormalizer.Canonicalize(stock.Cik) == canonicalCik
        );
        var (normalizedName, fromCoverRename) = ResolveEffectiveName(
            secCompany.Name,
            state.CoverNameChangesByIssuerId.GetValueOrDefault(existingStock.Id)
        );
        var presenting = UsEquityDirectory.MainLine(existingStock);
        if (
            presenting is { MarketCountryCode: "US", Active: true, DelistedOn: null }
            && presenting.Ticker != primaryTicker
            && secondaryTickers.Contains(presenting.Ticker)
            // A ticker another company presents stays with the collision path below.
            && !(
                state.PrimaryTickerToStock.TryGetValue(primaryTicker, out var holder)
                && holder.Id != existingStock.Id
            )
            && await HoldsPresentation(existingStock, presenting, primaryTicker, state)
        )
        {
            secondaryTickers =
            [
                .. secondaryTickers.Where(ticker => ticker != presenting.Ticker),
                primaryTicker,
            ];
            primaryTicker = presenting.Ticker;
        }
        var combinedSecondaryTickers = WithoutSuppressedTickers(
            existingStock.Id,
            MergeSecondaryTickers(
                primaryTicker,
                secondaryTickers,
                existingStock
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US" && (nativeListing.IsReferenceListed)
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList()
            ),
            state.SuppressedClaims
        );
        // Empty string counts as missing: the SEC metadata website field is blank for most
        // companies, and rows that captured that blank must stay eligible for a refill —
        // but only re-ask EDGAR once per recheck interval, not once per 15s cycle.
        // A shared-platform profile stored earlier counts as missing too, so the refill replaces it or
        // clears it for the other discovery sources. A site the liveness probe cleared stays with
        // discovery, which validates a candidate: EDGAR would hand the same dead address back raw.
        var clearedAsDead =
            string.IsNullOrEmpty(existingStock.Website)
            && existingStock.WebsiteLivenessCheckedAt != null;
        var missingWebsite =
            !clearedAsDead
            && (
                string.IsNullOrEmpty(existingStock.Website)
                || IssuerWebsitePolicy.IsSharedPlatform(existingStock.Website)
            )
            && ShouldAttemptWebsiteFetch(secCompany.Cik);
        var directoryChanged =
            UsEquityDirectory.MainLine(existingStock)?.Active != true
            || UsEquityDirectory.MainLine(existingStock).DelistedOn != null
            || UsEquityDirectory.MainLine(existingStock).Ticker != primaryTicker
            || existingStock.Name != normalizedName
            || !(
                existingStock
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US"
                        && (
                            nativeListing.IsDirectoryListed
                            && nativeListing.Id != (UsEquityDirectory.MainLine(existingStock)?.Id)
                        )
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList()
                ?? []
            )
                .ToHashSet(StringComparer.Ordinal)
                .SetEquals(combinedSecondaryTickers);

        if (!directoryChanged && !missingWebsite)
            return;

        // Ask EDGAR BEFORE taking the directory-write lock: the call can stall for minutes
        // and every other identity writer (price quotations, holdings) waits on that lock.
        var fetchedWebsite = missingWebsite ? await FetchWebsite(secCompany.Cik) : null;
        // A refill that answered nothing for a row already holding null is a no-op; do not
        // take the lock for it.
        if (!directoryChanged && fetchedWebsite == null && existingStock.Website == null)
            return;

        if (
            !TryFindCollidingObsoleteHolder(
                secCompany,
                existingStock,
                primaryTicker,
                state,
                out EquityIssuer obsoleteHolder
            )
        )
            return;

        var expectedHolderCik = obsoleteHolder?.Cik;
        var expectedHolderTicker = UsEquityDirectory.MainLine(obsoleteHolder)?.Ticker;
        var loadingSuppressions = false;
        var retiringObsolete = obsoleteHolder != null;
        var listed = false;
        IDbContextTransaction identityTransaction = null;
        EquityDirectorySnapshot holderSnapshot = null;
        EquityDirectorySnapshot directorySnapshot = null;

        try
        {
            identityTransaction = await state.CommonStockRepository.BeginDirectoryIdentityWrite(
                state.CancellationToken
            );
            EquityIssuer lockedObsoleteHolder = null;
            if (obsoleteHolder != null && obsoleteHolder.Id.CompareTo(existingStock.Id) < 0)
            {
                lockedObsoleteHolder = await state.CommonStockRepository.GetForUpdate(
                    obsoleteHolder.Id,
                    state.CancellationToken
                );
                existingStock = await state.CommonStockRepository.GetForUpdate(
                    existingStock.Id,
                    state.CancellationToken
                );
            }
            else
            {
                existingStock = await state.CommonStockRepository.GetForUpdate(
                    existingStock.Id,
                    state.CancellationToken
                );
                if (obsoleteHolder != null)
                {
                    lockedObsoleteHolder = await state.CommonStockRepository.GetForUpdate(
                        obsoleteHolder.Id,
                        state.CancellationToken
                    );
                }
            }
            if (existingStock == null)
                return;

            var suppressedForMerge = state.SuppressedClaims;
            if (_tickerSuppressions.Count > 0)
            {
                loadingSuppressions = true;
                suppressedForMerge = await LoadSuppressedClaims(
                    state.DbContext,
                    state.CancellationToken
                );
                loadingSuppressions = false;
                state.SuppressedClaims = suppressedForMerge;
                if (IsSuppressed(suppressedForMerge, existingStock.Id, primaryTicker))
                {
                    _logger.LogInformation(
                        "CIK {Cik} ticker {Ticker} became suppressed under the directory lock; leaving {IssuerId} for the next cycle",
                        secCompany.Cik,
                        primaryTicker,
                        existingStock.Id
                    );
                    return;
                }
                if (
                    canonicalCik != null
                    && state.EligibleTickersByCik.TryGetValue(canonicalCik, out var eligibleTickers)
                )
                {
                    var unsuppressed = WithoutSuppressedTickers(
                        existingStock.Id,
                        eligibleTickers,
                        suppressedForMerge
                    );
                    var recomputedPrimary = ChoosePrimaryTicker(canonicalCik, unsuppressed, state);
                    if (
                        !string.Equals(
                            recomputedPrimary,
                            preLockChosenPrimary,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        _logger.LogInformation(
                            "CIK {Cik} primary ticker selection changed under the directory lock ({Before} -> {After}); leaving {IssuerId} for the next cycle",
                            secCompany.Cik,
                            preLockChosenPrimary,
                            recomputedPrimary,
                            existingStock.Id
                        );
                        return;
                    }
                    var recomputedSecondaries = unsuppressed
                        .Where(ticker =>
                            !string.Equals(
                                ticker,
                                primaryTicker,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        .ToList();
                    secondaryTickers = await WithoutYieldedTickers(
                        secCompany,
                        existingStock.Id,
                        recomputedSecondaries,
                        state
                    );
                }
                else
                {
                    secondaryTickers = WithoutSuppressedTickers(
                        existingStock.Id,
                        secondaryTickers,
                        suppressedForMerge
                    );
                }
            }

            if (lockedObsoleteHolder != null)
            {
                ValidateRetirableIncumbent(
                    lockedObsoleteHolder,
                    expectedHolderCik,
                    expectedHolderTicker
                );
                holderSnapshot = new EquityDirectorySnapshot(state.DbContext, lockedObsoleteHolder);
                WithdrawObsoleteDirectoryClaims(lockedObsoleteHolder);
                await state.CommonStockRepository.SaveChanges();
            }
            retiringObsolete = false;

            combinedSecondaryTickers = WithoutSuppressedTickers(
                existingStock.Id,
                MergeSecondaryTickers(
                    primaryTicker,
                    secondaryTickers,
                    existingStock
                        .Securities.SelectMany(security => security.Listings)
                        .Where(listing =>
                            listing.MarketCountryCode == "US" && listing.IsReferenceListed
                        )
                        .Select(listing => listing.Ticker)
                        .ToList()
                ),
                suppressedForMerge
            );
            directorySnapshot = new EquityDirectorySnapshot(state.DbContext, existingStock);
            var firstListing = existingStock.Presentation == null;
            // Save old values for change detection.
            var oldUsListing = UsEquityDirectory.MainLine(existingStock)
                is { MarketCountryCode: "US" } usListing
                ? usListing
                : null;
            var oldTicker = oldUsListing?.Ticker;
            var oldActive = oldUsListing?.Active == true;
            var oldDelistedOn = oldUsListing?.DelistedOn;
            var oldName = existingStock.Name;
            var oldSecondaryTickers = existingStock
                .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                .Where(nativeListing =>
                    nativeListing.MarketCountryCode == "US"
                    && (
                        nativeListing.IsDirectoryListed
                        && nativeListing.Id != (UsEquityDirectory.MainLine(existingStock)?.Id)
                    )
                )
                .Select(nativeListing => nativeListing.Ticker)
                .ToList();
            var oldWebsite = existingStock.Website;
            var activeUsListingsBefore = existingStock
                .Securities.SelectMany(security => security.Listings)
                .Where(listing => listing.MarketCountryCode == "US" && listing.Active)
                .Select(listing => listing.Id)
                .ToHashSet();

            if (
                missingWebsite
                && (
                    string.IsNullOrEmpty(existingStock.Website)
                    || IssuerWebsitePolicy.IsSharedPlatform(existingStock.Website)
                )
            )
            {
                // A cleared shared platform must not wait out discovery's cooldown before a real site is sought.
                if (fetchedWebsite == null && !string.IsNullOrEmpty(existingStock.Website))
                    existingStock.WebsiteCheckedAt = null;
                existingStock.Website = fetchedWebsite;
            }

            UsEquityDirectory.SelectPrimary(existingStock, primaryTicker);
            UsEquityDirectory.MainLine(existingStock).Active = true;
            UsEquityDirectory.MainLine(existingStock).DelistedOn = null;
            // Preserve the former company name as an alias only for EDGAR-driven renames; cover-page
            // renames carry dated former-name history through IssuerFormerName without polluting NameAliases.
            // Assign a new list so EquityDirectorySnapshot.Restore() sees the original reference on rollback.
            if (
                !fromCoverRename
                && !string.IsNullOrWhiteSpace(oldName)
                && !string.Equals(oldName, normalizedName, StringComparison.OrdinalIgnoreCase)
                && (
                    existingStock.NameAliases == null
                    || !existingStock.NameAliases.Contains(
                        oldName,
                        StringComparer.OrdinalIgnoreCase
                    )
                )
            )
                existingStock.NameAliases = [.. existingStock.NameAliases ?? [], oldName];
            existingStock.Name = normalizedName;
            UsEquityDirectory.ReplaceDirectorySymbols(
                existingStock,
                primaryTicker,
                combinedSecondaryTickers,
                activate: true
            );
            var withdrawalCleaned = await CleanUpDeactivatedDirectoryListings(
                existingStock,
                activeUsListingsBefore,
                suppressedForMerge,
                state,
                state.CancellationToken
            );

            if (
                lockedObsoleteHolder == null
                && !withdrawalCleaned
                && UsEquityDirectory.MainLine(existingStock).Ticker == oldTicker
                && UsEquityDirectory.MainLine(existingStock).Active == oldActive
                && UsEquityDirectory.MainLine(existingStock).DelistedOn == oldDelistedOn
                && existingStock.Name == oldName
                && oldSecondaryTickers
                    .ToHashSet(StringComparer.Ordinal)
                    .SetEquals(
                        existingStock
                            .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                            .Where(nativeListing =>
                                nativeListing.MarketCountryCode == "US"
                                && (
                                    nativeListing.IsDirectoryListed
                                    && nativeListing.Id
                                        != (UsEquityDirectory.MainLine(existingStock)?.Id)
                                )
                            )
                            .Select(nativeListing => nativeListing.Ticker)
                            .ToList()
                    )
                && existingStock.Website == oldWebsite
            )
                return;

            // A ticker change orphans every URL published under the old symbol — record it
            // as a redirect alias BEFORE the manager's save so alias and rename commit in
            // the same unit of work. Staged only; the catch below unwinds it on rollback.
            if (
                oldTicker != null
                && oldTicker != primaryTicker
                && !IsSuppressed(suppressedForMerge, existingStock.Id, oldTicker)
            )
                await state.CommonStockManager.RecordTickerAlias(existingStock, oldTicker);

            await state.CommonStockManager.Update(existingStock);
            if (identityTransaction != null)
                await identityTransaction.CommitAsync(state.CancellationToken);
            listed = firstListing;

            if (obsoleteHolder != null)
            {
                UntrackRetiredStock(obsoleteHolder, expectedHolderTicker, state);
                _logger.LogInformation(
                    "Retired obsolete company {Name} (CIK: {Cik}) holding ticker {Ticker} without deleting its history",
                    obsoleteHolder.Name,
                    expectedHolderCik,
                    primaryTicker
                );
            }

            if (oldTicker != primaryTicker)
            {
                if (oldTicker != null)
                    state.ExistingPrimaryTickers.Remove(oldTicker);
                state.ExistingPrimaryTickers.Add(primaryTicker);
                if (oldTicker != null)
                    state.PrimaryTickerToStock.Remove(oldTicker);
                state.PrimaryTickerToStock[primaryTicker] = existingStock;
            }

            _logger.LogDebug(
                "Updated company: {OldTicker} -> {NewTicker}, {OldName} -> {NewName}",
                oldTicker,
                primaryTicker,
                oldName,
                secCompany.Name
            );
        }
        catch (Exception ex) when (!loadingSuppressions && ex is not OperationCanceledException)
        {
            if (identityTransaction != null)
                await identityTransaction.RollbackAsync();
            directorySnapshot?.Restore();
            holderSnapshot?.Restore();
            // Unwind any alias changes RecordTickerAlias staged for this failed rename — a
            // pending insert (the new alias) or delete (the last-writer-wins reclaim of a
            // stale one) would otherwise ride along on the NEXT SaveChanges of this
            // long-lived sync context, recording a redirect for a rename that never landed.
            // Earlier stocks in the batch already committed theirs (Update saves per stock),
            // so only this rename's pending entries can be in these states.
            if (state.DbContext != null && directorySnapshot != null)
            {
                foreach (
                    var aliasEntry in state
                        .DbContext.ChangeTracker.Entries<EquityIssuerTickerAlias>()
                        .Where(e => e.State is EntityState.Added or EntityState.Deleted)
                        .ToList()
                )
                {
                    aliasEntry.State =
                        aliasEntry.State == EntityState.Added
                            ? EntityState.Detached
                            : EntityState.Unchanged;
                }
            }
            if (retiringObsolete)
            {
                _logger.LogError(
                    ex,
                    "Error removing obsolete company for ticker {Ticker}",
                    primaryTicker
                );
                await ReportError("CompanySync.RetireObsolete", ex, $"ticker: {primaryTicker}");
            }
            else
            {
                _logger.LogError(
                    ex,
                    "Error updating company {Ticker} - {Name} (CIK: {Cik})",
                    primaryTicker,
                    secCompany.Name,
                    secCompany.Cik
                );
                await ReportError(
                    "CompanySync.UpdateStock",
                    ex,
                    $"ticker: {primaryTicker}, cik: {secCompany.Cik}"
                );
            }
        }
        finally
        {
            if (identityTransaction != null)
                await identityTransaction.DisposeAsync();
        }

        if (listed)
            await ResetFilingSync(state, existingStock);
    }

    // A filer followed before it listed was synced for its registration statements only (SecForm.SyncsFor).
    // Dropping its sync stamp puts it first in the scraper's next reconciliation, so its other forms (Form 3s,
    // the closing 8-K) arrive within minutes of the listing, as a newly created company's do.
    private async Task ResetFilingSync(StockSyncState state, EquityIssuer issuer)
    {
        List<CompanyFilingSyncState> stamps = [];
        try
        {
            stamps = await state
                .DbContext.Set<CompanyFilingSyncState>()
                .Where(stamp => stamp.EquityIssuerId == issuer.Id)
                .ToListAsync();
            if (stamps.Count == 0)
                return;
            state.DbContext.RemoveRange(stamps);
            await state.DbContext.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A kept stamp only delays the other forms to the 24-hour reconciliation. The queued delete must
            // not ride the run's next save, which would fail it if this one landed and only its reply was lost.
            foreach (var stamp in stamps)
                state.DbContext.Entry(stamp).State = EntityState.Detached;
            _logger.LogWarning(
                ex,
                "Could not reset the filing sync of newly listed {IssuerId}",
                issuer.Id
            );
        }
    }

    // Identifies any out-of-feed incumbent primary-ticker holder that must be retired inside the
    // directory-write transaction before existingStock takes primaryTicker; returns false when an
    // active SEC registrant or reference-covered listing blocks the update.
    private bool TryFindCollidingObsoleteHolder(
        CompanyInfo secCompany,
        EquityIssuer existingStock,
        string primaryTicker,
        StockSyncState state,
        out EquityIssuer obsoleteHolder
    )
    {
        obsoleteHolder = null;
        // Only a collision against another company's primary ticker blocks us; this stock's own
        // listing holds the ticker only while active, since a withdrawn listing keeps its symbol
        // after another issuer took the ticker over. Secondary-ticker overlap is allowed by the domain.
        if (
            UsEquityDirectory.MainLine(existingStock)
                is { MarketCountryCode: "US", Active: true } currentUsListing
                && currentUsListing.Ticker == primaryTicker
            || !state.ExistingPrimaryTickers.Contains(primaryTicker)
        )
            return true;

        // Resolve the holder over every row, not just SEC-feed-scoped ExistingStocks: the holder
        // to displace is precisely the one whose own CIK dropped out of the feed.
        state.PrimaryTickerToStock.TryGetValue(primaryTicker, out EquityIssuer tickerHolder);
        if (
            tickerHolder != null
            && !state.SecCiks.Contains(CikNormalizer.Canonicalize(tickerHolder.Cik))
        )
        {
            if (HasReferenceCoverage(tickerHolder))
            {
                _logger.LogWarning(
                    "Cannot assign SEC ticker {Ticker} to CIK {IncomingCik}: its incumbent CIK {IncumbentCik} has active reference-directory coverage; preserving the incumbent and its price history",
                    primaryTicker,
                    secCompany.Cik,
                    tickerHolder.Cik
                );
                return false;
            }

            obsoleteHolder = tickerHolder;
            return true;
        }

        _logger.LogWarning(
            "Cannot update {OldTicker} to {NewTicker} (CIK: {Cik}) - ticker already in use by active company, skipping",
            UsEquityDirectory.MainLine(existingStock)?.Ticker,
            primaryTicker,
            secCompany.Cik
        );
        return false;
    }

    private async Task ReplaceObsoleteStock(
        CompanyInfo secCompany,
        string primaryTicker,
        List<string> secondaryTickers,
        StockSyncState state
    )
    {
        // The ticker holder may not be in state.ExistingStocks (which is scoped to CIKs in
        // SEC's current feed). Look in the full in-memory map so we also see holders whose
        // own CIK dropped out of the feed.
        state.PrimaryTickerToStock.TryGetValue(primaryTicker, out EquityIssuer obsoleteStock);

        if (obsoleteStock == null)
        {
            _logger.LogWarning(
                "Company {CompanyName} (CIK: {Cik}) has ticker {Ticker} marked as taken but the holder could not be loaded, skipping",
                secCompany.Name,
                secCompany.Cik,
                primaryTicker
            );
            return;
        }

        // A reorganization moves the ticker to a new CIK that filed to succeed the holder's
        // registration; the holder then continues under that CIK instead of being retired.
        if (
            await TryAdoptSuccessorCik(
                secCompany,
                obsoleteStock,
                primaryTicker,
                secondaryTickers,
                state
            )
        )
            return;

        if (state.SecCiks.Contains(CikNormalizer.Canonicalize(obsoleteStock.Cik)))
        {
            if (IsSuppressed(state.SuppressedClaims, obsoleteStock.Id, primaryTicker))
                return;
            // Both CIKs are active in SEC's feed — this is the legitimate parent/subsidiary
            // case (e.g. ATAI Life Sciences + AtaiBeckley sharing ATAI). Resolve which one
            // is the listed parent and attach the loser as a SecondaryCik on the winner
            // so its filings still flow through, without re-warning on future syncs.
            await ResolveTickerCollision(secCompany, obsoleteStock, primaryTicker, state);
            return;
        }

        if (HasReferenceCoverage(obsoleteStock))
        {
            _logger.LogWarning(
                "Cannot replace ticker {Ticker} with SEC CIK {IncomingCik}: incumbent CIK {IncumbentCik} has active reference-directory coverage; preserving the incumbent and its price history",
                primaryTicker,
                secCompany.Cik,
                obsoleteStock.Cik
            );
            return;
        }

        // Ask EDGAR outside the directory-write lock, then revalidate suppressions and retire +
        // create atomically inside one transaction so a failed or suppressed replacement never
        // strands the incumbent retired.
        var website = await FetchWebsite(secCompany.Cik);
        var expectedObsoleteCik = obsoleteStock.Cik;
        var expectedObsoleteTicker = UsEquityDirectory.MainLine(obsoleteStock)?.Ticker;
        var canonicalIncomingCik = CikNormalizer.Canonicalize(secCompany.Cik);
        var loadingSuppressions = false;
        IDbContextTransaction identityTransaction = null;
        EquityDirectorySnapshot obsoleteSnapshot = null;
        EquityIssuer candidateStock = null;

        try
        {
            identityTransaction = await state.CommonStockRepository.BeginDirectoryIdentityWrite(
                state.CancellationToken
            );
            EquityIssuer lockedObsolete = await state.CommonStockRepository.GetForUpdate(
                obsoleteStock.Id,
                state.CancellationToken
            );
            if (_tickerSuppressions.Count > 0)
            {
                loadingSuppressions = true;
                var suppressedUnderLock = await LoadSuppressedClaims(
                    state.DbContext,
                    state.CancellationToken
                );
                loadingSuppressions = false;
                state.SuppressedClaims = suppressedUnderLock;

                var existingIssuerIds = await FindIssuerIdsByCik(
                    canonicalIncomingCik,
                    secCompany.Cik,
                    state
                );
                if (
                    existingIssuerIds.Count > 0
                    && suppressedUnderLock.Any(claim =>
                        existingIssuerIds.Contains(claim.EquityIssuerId)
                    )
                )
                {
                    _logger.LogInformation(
                        "Existing issuer for CIK {Cik} has a suppressed claim under the directory lock; deferring replacement of ticker {Ticker}",
                        secCompany.Cik,
                        primaryTicker
                    );
                    return;
                }
            }

            if (lockedObsolete != null)
            {
                ValidateRetirableIncumbent(
                    lockedObsolete,
                    expectedObsoleteCik,
                    expectedObsoleteTicker
                );
                obsoleteSnapshot = new EquityDirectorySnapshot(state.DbContext, lockedObsolete);
                WithdrawObsoleteDirectoryClaims(lockedObsolete);
                await state.CommonStockRepository.SaveChanges();
            }

            candidateStock = BuildCommonStock(secCompany, primaryTicker, secondaryTickers, website);
            EquityIssuer newStock = await state.CommonStockManager.Create(candidateStock);
            if (identityTransaction != null)
                await identityTransaction.CommitAsync(state.CancellationToken);

            UntrackRetiredStock(obsoleteStock, expectedObsoleteTicker, state);
            AddAndTrack(newStock, secCompany.Cik, primaryTicker, state);

            _logger.LogInformation(
                "Replaced obsolete company {OldName} (CIK: {OldCik}) with {NewName} (CIK: {NewCik}) for ticker {Ticker}",
                obsoleteStock.Name,
                expectedObsoleteCik,
                secCompany.Name,
                secCompany.Cik,
                primaryTicker
            );
        }
        catch (Exception ex) when (!loadingSuppressions && ex is not OperationCanceledException)
        {
            if (identityTransaction != null)
                await identityTransaction.RollbackAsync();
            obsoleteSnapshot?.Restore();
            DetachFailedNewStock(state.DbContext, candidateStock);
            _logger.LogError(ex, "Error replacing company for ticker {Ticker}", primaryTicker);
            await ReportError(
                "CompanySync.ReplaceStock",
                ex,
                $"ticker: {primaryTicker}, cik: {secCompany.Cik}"
            );
        }
        finally
        {
            if (identityTransaction != null)
                await identityTransaction.DisposeAsync();
        }
    }

    // The ticker ledger closes the predecessor's span at the last capture that listed it, a day or a
    // few before a succession is seen; a longer gap is a lapsed entry, not a handover.
    private static readonly TimeSpan SuccessorHandoverWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// Continues <paramref name="incumbent"/> under <paramref name="secCompany"/>'s CIK when that
    /// CIK recently filed a successor-issuer report (<see cref="SecRegistrantFilings.LatestSuccessorRegistration"/>):
    /// the predecessor CIK becomes a secondary CIK, so the one issuer keeps its filings, facts and
    /// history. Returns true when the incoming company needs no further handling this cycle. That
    /// includes an unreadable EDGAR index and a failed write, because retiring the incumbent would
    /// strand its history; the next cycle tries again. A reorganization whose report lands only
    /// after SEC's directory moved the ticker still splits into two issuers and is repaired by the
    /// issuer merge lane, not here.
    /// </summary>
    private async Task<bool> TryAdoptSuccessorCik(
        CompanyInfo secCompany,
        EquityIssuer incumbent,
        string primaryTicker,
        List<string> secondaryTickers,
        StockSyncState state
    )
    {
        if (incumbent.Cik == null)
            return false;
        // Only SEC's listed holder of the ticker up to this capture can be the predecessor: a registrant
        // whose directory entry lapsed long ago lost the ticker to an unrelated company that recycled it.
        var canonicalPredecessor = CikNormalizer.Canonicalize(incumbent.Cik);
        var identityTicker = TickerNormalizer.NormalizeIdentity(primaryTicker);
        var handoverSince = DateOnly
            .FromDateTime(DateTime.UtcNow)
            .AddDays(-SuccessorHandoverWindow.Days);
        var heldUntilNow = await state
            .DbContext.Set<SecTickerDirectoryObservation>()
            .AnyAsync(observation =>
                observation.Cik == canonicalPredecessor
                && observation.Ticker == identityTicker
                && observation.LastObservedOn >= handoverSince
            );
        if (!heldUntilNow)
            return false;

        CompanyMetadata metadata = null;
        HttpRequestException failure = null;
        try
        {
            metadata = await _secEdgarClient.GetCompanyMetadata(secCompany.Cik);
        }
        catch (HttpRequestException ex)
        {
            failure = ex;
        }
        if (metadata == null)
        {
            _logger.LogWarning(
                failure,
                "EDGAR submissions for CIK {Cik} claiming ticker {Ticker} are unreadable; keeping CIK {IncumbentCik} until the next cycle",
                secCompany.Cik,
                primaryTicker,
                incumbent.Cik
            );
            return true;
        }
        var registration = metadata.SuccessorRegistration;
        if (
            !SecRegistrantFilings.IsCurrentSuccessorRegistration(
                registration,
                DateOnly.FromDateTime(DateTime.UtcNow)
            )
        )
            return false;

        var predecessorCik = incumbent.Cik;
        var canonicalSuccessor = CikNormalizer.Canonicalize(secCompany.Cik);
        // Recorded with the move, so later evidence is dated against this takeover rather than an
        // earlier, abandoned appearance of the successor or a co-registrant's ledger span.
        var handoverOn =
            (
                await SuccessorTickerHandover.FromLedger(
                    state.DbContext,
                    secCompany.Cik,
                    [predecessorCik],
                    primaryTicker
                )
            )?.HandoverOn
            ?? DateOnly.FromDateTime(DateTime.UtcNow);
        await using var identityTransaction =
            await state.CommonStockRepository.BeginDirectoryIdentityWrite(state.CancellationToken);
        // Directory lock, CUSIP lock, then the issuer row: the order SetCusip and the merge take them in,
        // so a fails-to-deliver write on this issuer can never hold the row while waiting for the CUSIP lock.
        await state.CommonStockRepository.BeginCusipIdentityWrite(state.CancellationToken);
        var issuer = await state.CommonStockRepository.GetForUpdate(
            incumbent.Id,
            state.CancellationToken
        );
        if (issuer == null)
        {
            _logger.LogWarning(
                "Ticker {Ticker} holder CIK {IncumbentCik} vanished before CIK {Cik} could succeed it; retrying next cycle",
                primaryTicker,
                predecessorCik,
                secCompany.Cik
            );
            return true;
        }
        var suppressedForMerge = state.SuppressedClaims;
        if (_tickerSuppressions.Count > 0)
        {
            suppressedForMerge = await LoadSuppressedClaims(
                state.DbContext,
                state.CancellationToken
            );
            state.SuppressedClaims = suppressedForMerge;
            if (IsSuppressed(suppressedForMerge, issuer.Id, primaryTicker))
            {
                _logger.LogInformation(
                    "Ticker {Ticker} is suppressed for incumbent {IssuerId} (CIK: {IncumbentCik}) under the directory lock; skipping successor adoption of CIK {Cik}",
                    primaryTicker,
                    issuer.Id,
                    predecessorCik,
                    secCompany.Cik
                );
                return true;
            }
            if (
                canonicalSuccessor != null
                && state.EligibleTickersByCik.TryGetValue(
                    canonicalSuccessor,
                    out var eligibleTickers
                )
            )
            {
                var unsuppressed = WithoutSuppressedTickers(
                    issuer.Id,
                    eligibleTickers,
                    suppressedForMerge
                );
                var recomputedPrimary = ChoosePrimaryTicker(
                    canonicalSuccessor,
                    unsuppressed,
                    state
                );
                if (
                    !string.Equals(
                        recomputedPrimary,
                        primaryTicker,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    _logger.LogInformation(
                        "Primary ticker selection for successor CIK {Cik} on incumbent {IssuerId} (CIK: {IncumbentCik}) changed under the directory lock; skipping successor adoption until the next cycle",
                        secCompany.Cik,
                        issuer.Id,
                        predecessorCik
                    );
                    return true;
                }
                var recomputedSecondaries = unsuppressed
                    .Where(ticker =>
                        !string.Equals(ticker, primaryTicker, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToList();
                secondaryTickers = await WithoutYieldedTickers(
                    secCompany,
                    issuer.Id,
                    recomputedSecondaries,
                    state
                );
            }
            else
            {
                secondaryTickers = WithoutSuppressedTickers(
                    issuer.Id,
                    secondaryTickers,
                    suppressedForMerge
                );
            }
        }
        var directorySnapshot = new EquityDirectorySnapshot(state.DbContext, issuer);
        var oldName = issuer.Name;
        var activeUsListingsBefore = issuer
            .Securities.SelectMany(security => security.Listings)
            .Where(listing => listing.MarketCountryCode == "US" && listing.Active)
            .Select(listing => listing.Id)
            .ToHashSet();
        try
        {
            issuer.SecondaryCiks = issuer
                .SecondaryCiks.Where(cik => CikNormalizer.Canonicalize(cik) != canonicalSuccessor)
                .Append(predecessorCik)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            issuer.Cik = secCompany.Cik;
            issuer.Name = NormalizeCompanyName(secCompany.Name);
            if (
                !string.IsNullOrWhiteSpace(oldName)
                && !string.Equals(oldName, issuer.Name, StringComparison.OrdinalIgnoreCase)
                && !issuer.NameAliases.Contains(oldName, StringComparer.OrdinalIgnoreCase)
            )
                issuer.NameAliases = [.. issuer.NameAliases, oldName];
            if (!string.IsNullOrWhiteSpace(metadata.EntityType))
                issuer.EntityType = metadata.EntityType;
            // The registrant profile is read again under the successor CIK.
            issuer.SecRegistrantProfileReadOn = null;
            issuer.BdcHistoryReadOn = null;
            UsEquityDirectory.ReplaceDirectorySymbols(
                issuer,
                primaryTicker,
                WithoutSuppressedTickers(
                    issuer.Id,
                    MergeSecondaryTickers(
                        primaryTicker,
                        secondaryTickers,
                        issuer
                            .Securities.SelectMany(security => security.Listings)
                            .Where(listing =>
                                listing.MarketCountryCode == "US" && listing.IsReferenceListed
                            )
                            .Select(listing => listing.Ticker)
                            .ToList()
                    ),
                    suppressedForMerge
                ),
                activate: true
            );
            await CleanUpDeactivatedDirectoryListings(
                issuer,
                activeUsListingsBefore,
                suppressedForMerge,
                state,
                state.CancellationToken
            );
            // In the same write as the CIK move: once moved, the issuer never comes back through here.
            var released = await state.CommonStockManager.StagePredecessorIdentityRelease(
                issuer,
                handoverOn
            );
            state.CommonStockRepository.AddSuccession(
                new EquityIssuerSuccession
                {
                    EquityIssuerId = issuer.Id,
                    PredecessorCik = canonicalPredecessor ?? predecessorCik,
                    SuccessorCik = canonicalSuccessor ?? secCompany.Cik,
                    Ticker = primaryTicker,
                    HandoverOn = handoverOn,
                    ReleasedCusip = released.Cusip,
                    ReleasedIsin = released.Isin,
                }
            );
            await state.CommonStockManager.Update(issuer);
            if (identityTransaction != null)
                await identityTransaction.CommitAsync(state.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (identityTransaction != null)
                await identityTransaction.RollbackAsync();
            directorySnapshot.Restore();
            _logger.LogError(
                ex,
                "Error continuing {Ticker} under successor CIK {Cik} (predecessor CIK: {PredecessorCik})",
                primaryTicker,
                secCompany.Cik,
                predecessorCik
            );
            await ReportError(
                "CompanySync.AdoptSuccessor",
                ex,
                $"ticker: {primaryTicker}, cik: {secCompany.Cik}, predecessor: {predecessorCik}"
            );
            return true;
        }

        // SEC's directory may keep listing the predecessor CIK for a while; it is now an attached
        // registrant of this issuer and is skipped like any other.
        if (canonicalPredecessor != null)
        {
            state.ExistingCiks.Remove(canonicalPredecessor);
            state.SecondaryCikToParent[canonicalPredecessor] = issuer;
        }
        if (canonicalSuccessor != null)
            state.ExistingCiks.Add(canonicalSuccessor);
        state.ExistingStocks.Remove(incumbent);
        state.ExistingStocks.Add(issuer);
        state.ExistingPrimaryTickers.Add(primaryTicker);
        state.PrimaryTickerToStock[primaryTicker] = issuer;

        _logger.LogInformation(
            "Continued {Ticker} under successor CIK {Cik} ({Name}); predecessor CIK {PredecessorCik} stays attached (Form {Form} filed {FiledOn})",
            primaryTicker,
            secCompany.Cik,
            issuer.Name,
            predecessorCik,
            registration.Form,
            registration.FiledOn
        );
        return true;
    }

    internal const string PredecessorIdentityReleaseCursor =
        "CompanySync.PredecessorIdentityReleaseV1";

    /// <summary>
    /// Finite repair: issuers continued under a successor CIK before adoptions were recorded still hold
    /// the predecessor's identity and have no handover to date evidence against. Each is recorded and
    /// released like a new adoption, under the same locks, so a concurrent fails-to-deliver write or a
    /// second worker never acts on a stale read. The ledger alone cannot tell a succession from a
    /// co-registrant SEC listed a day earlier, so the successor-issuer report must corroborate it. The
    /// pass stamps its cursor once EDGAR answered for every candidate; retire it once that ran in
    /// production.
    /// </summary>
    private async Task ReleaseAdoptedPredecessorIdentities(
        StockSyncState state,
        IServiceProvider services
    )
    {
        var cancellationToken = _syncCancellationToken;
        var repository = state.CommonStockRepository;
        try
        {
            var cursors = services.GetRequiredService<BackfillStateRepository>();
            if (await cursors.GetByName(PredecessorIdentityReleaseCursor) != null)
                return;
            var candidates = await repository
                .GetAll()
                .Where(issuer =>
                    issuer.SecondaryCiks.Count > 0
                    && !repository
                        .GetSuccessions()
                        .Any(succession => succession.EquityIssuerId == issuer.Id)
                )
                .ToListAsync(cancellationToken);
            var answered = true;
            foreach (
                var candidate in candidates.Where(issuer =>
                    issuer.Cik != null
                    && UsEquityDirectory.MainLine(issuer) is { MarketCountryCode: "US" }
                )
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ticker = UsEquityDirectory.MainLine(candidate).Ticker;
                var handover = await SuccessorTickerHandover.FromLedger(
                    state.DbContext,
                    candidate.Cik,
                    candidate.SecondaryCiks,
                    ticker
                );
                if (handover == null)
                    continue;
                var metadata = await ReadMetadata(candidate.Cik);
                if (metadata == null)
                {
                    answered = false;
                    continue;
                }
                if (!ReportsSuccessionAt(metadata.SuccessorRegistration, handover.Value.HandoverOn))
                    continue;
                await RecordEarlierAdoption(state, candidate, ticker, handover.Value);
            }
            if (!answered)
                return;
            cursors.Add(
                new BackfillState
                {
                    Name = PredecessorIdentityReleaseCursor,
                    LastFullRescanAt = DateTime.UtcNow,
                }
            );
            await cursors.SaveChanges();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error releasing identities carried across successor adoptions");
            await ReportError("CompanySync.ReleasePredecessorIdentities", ex, "");
        }
    }

    // Null when EDGAR did not answer; an answer may still carry no successor-issuer report.
    private async Task<CompanyMetadata> ReadMetadata(string cik)
    {
        try
        {
            return await _secEdgarClient.GetCompanyMetadata(cik);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "EDGAR submissions for CIK {Cik} are unreadable; its earlier adoption is checked next cycle",
                cik
            );
            return null;
        }
    }

    // The report an adoption required: filed within the window before the takeover, or in the days
    // the ledger takes to close the predecessor's span after it.
    private static bool ReportsSuccessionAt(
        SuccessorRegistration registration,
        DateOnly handoverOn
    ) =>
        SecRegistrantFilings.IsCurrentSuccessorRegistration(registration, handoverOn)
        && registration.FiledOn.DayNumber - handoverOn.DayNumber <= SuccessorHandoverWindow.Days;

    private async Task RecordEarlierAdoption(
        StockSyncState state,
        EquityIssuer candidate,
        string ticker,
        (DateOnly HandoverOn, string PredecessorCik) handover
    )
    {
        var repository = state.CommonStockRepository;
        await using var transaction = await repository.BeginDirectoryIdentityWrite();
        await repository.BeginCusipIdentityWrite();
        var issuer = await repository.GetForUpdate(candidate.Id);
        // Decided again under the locks: another worker may have recorded it, or the issuer moved on.
        if (
            issuer == null
            || CikNormalizer.Canonicalize(issuer.Cik) != CikNormalizer.Canonicalize(candidate.Cik)
            || UsEquityDirectory.MainLine(issuer)?.Ticker != ticker
            || await repository
                .GetSuccessions()
                .AnyAsync(succession => succession.EquityIssuerId == issuer.Id)
        )
            return;
        var snapshot = new EquityDirectorySnapshot(state.DbContext, issuer);
        try
        {
            var released = await state.CommonStockManager.StagePredecessorIdentityRelease(
                issuer,
                handover.HandoverOn
            );
            repository.AddSuccession(
                new EquityIssuerSuccession
                {
                    EquityIssuerId = issuer.Id,
                    PredecessorCik = handover.PredecessorCik,
                    SuccessorCik = CikNormalizer.Canonicalize(issuer.Cik),
                    Ticker = ticker,
                    HandoverOn = handover.HandoverOn,
                    ReleasedCusip = released.Cusip,
                    ReleasedIsin = released.Isin,
                }
            );
            await repository.SaveChanges();
            if (transaction != null)
                await transaction.CommitAsync();
            _logger.LogInformation(
                "Recorded the {Handover} handover of {Ticker} to CIK {Cik}; released CUSIP {Cusip} and ISIN {Isin}",
                handover.HandoverOn,
                ticker,
                issuer.Cik,
                released.Cusip,
                released.Isin
            );
        }
        catch
        {
            snapshot.Restore();
            throw;
        }
    }

    private async Task CreateNewStock(
        CompanyInfo secCompany,
        string primaryTicker,
        List<string> secondaryTickers,
        StockSyncState state
    )
    {
        EquityIssuer candidateStock = null;
        try
        {
            var website = await FetchWebsite(secCompany.Cik);
            candidateStock = BuildCommonStock(secCompany, primaryTicker, secondaryTickers, website);
            EquityIssuer newStock = await state.CommonStockManager.Create(candidateStock);

            AddAndTrack(newStock, secCompany.Cik, primaryTicker, state);
            _logger.LogDebug(
                "Created new company: {Ticker} - {Name} (CIK: {Cik})",
                primaryTicker,
                secCompany.Name,
                secCompany.Cik
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Detach failed entity graph to prevent cascading DbContext errors.
            DetachFailedNewStock(state.DbContext, candidateStock);
            _logger.LogError(
                ex,
                "Error creating company {Ticker} - {Name} (CIK: {Cik})",
                primaryTicker,
                secCompany.Name,
                secCompany.Cik
            );
            await ReportError(
                "CompanySync.CreateStock",
                ex,
                $"ticker: {primaryTicker}, cik: {secCompany.Cik}"
            );
        }
    }

    private async Task<bool> IsOperatingCompany(CompanyInfo company)
    {
        if (company.EntityType != null)
            return company.IsOperatingCompany;

        var entityType = await _secEdgarClient.GetEntityType(company.Cik);
        company.EntityType = entityType;

        if (!company.IsOperatingCompany)
        {
            _logger.LogDebug(
                "Skipping non-operating entity {Name} (CIK: {Cik}, type: {Type})",
                company.Name,
                company.Cik,
                entityType ?? "unknown"
            );
        }

        return company.IsOperatingCompany;
    }

    /// <summary>
    /// Handles the case where two CIKs in SEC's feed both claim the same primary ticker.
    /// Decides the rightful owner via (listed-on-exchange &gt; operating &gt; older CIK) and
    /// attaches the loser's CIK to the winner's <see cref="CommonStock.SecondaryCiks"/> so
    /// the subsidiary's filings still flow through and we don't re-warn on every sync.
    /// </summary>
    private async Task ResolveTickerCollision(
        CompanyInfo incoming,
        EquityIssuer incumbent,
        string ticker,
        StockSyncState state
    )
    {
        bool incumbentWins;
        try
        {
            incumbentWins = await ShouldIncumbentWin(incoming, incumbent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex,
                "Error resolving ticker collision for {Ticker} between CIKs {IncomingCik} and {IncumbentCik}",
                ticker,
                incoming.Cik,
                incumbent.Cik
            );
            await ReportError(
                "CompanySync.ResolveTickerCollision",
                ex,
                $"ticker: {ticker}, incoming: {incoming.Cik}, incumbent: {incumbent.Cik}"
            );
            return;
        }

        if (!incumbentWins)
        {
            // Authoritative signals say the incoming CIK is the rightful holder. We
            // don't auto-swap (that would delete or rewrite the incumbent's history);
            // surface a warning once and rely on operator intervention.
            _logger.LogWarning(
                "Ticker {Ticker} appears to belong to incoming CIK {IncomingCik} ({IncomingName}) "
                    + "rather than incumbent CIK {IncumbentCik} ({IncumbentName}). Manual review required.",
                ticker,
                incoming.Cik,
                incoming.Name,
                incumbent.Cik,
                incumbent.Name
            );
            return;
        }

        await AttachAsSubsidiary(incumbent, incoming, ticker, state);
    }

    private async Task AttachAsSubsidiary(
        EquityIssuer incumbent,
        CompanyInfo incoming,
        string ticker,
        StockSyncState state
    )
    {
        var canonicalIncomingCik = CikNormalizer.Canonicalize(incoming.Cik);
        if (canonicalIncomingCik == null)
            return;

        if (
            incumbent.SecondaryCiks.Any(cik =>
                CikNormalizer.Canonicalize(cik) == canonicalIncomingCik
            )
        )
            return;

        await using var transaction =
            _tickerSuppressions.Count > 0
                ? await state.CommonStockRepository.BeginDirectoryIdentityWrite(
                    state.CancellationToken
                )
                : null;
        if (_tickerSuppressions.Count > 0)
        {
            incumbent = await state.CommonStockRepository.GetForUpdate(
                incumbent.Id,
                state.CancellationToken
            );
            if (incumbent == null)
                return;
            var suppressedUnderLock = await LoadSuppressedClaims(
                state.DbContext,
                state.CancellationToken
            );
            state.SuppressedClaims = suppressedUnderLock;
            var incomingIssuerIds = await FindIssuerIdsByCik(
                canonicalIncomingCik,
                incoming.Cik,
                state
            );
            if (
                IsSuppressed(suppressedUnderLock, incumbent.Id, ticker)
                || incomingIssuerIds.Any(id => IsSuppressed(suppressedUnderLock, id, ticker))
                || incumbent.SecondaryCiks.Any(cik =>
                    CikNormalizer.Canonicalize(cik) == canonicalIncomingCik
                )
            )
                return;
        }

        var previousSecondaryCiks = incumbent.SecondaryCiks;
        var snapshot =
            state.DbContext != null
                ? new EquityDirectorySnapshot(state.DbContext, incumbent)
                : null;
        var committed = false;
        try
        {
            incumbent.SecondaryCiks = [.. previousSecondaryCiks, incoming.Cik];
            // Save directly via the repository — manager.Update would re-run the full
            // uniqueness validation against the incumbent's own Ticker/CIK, which is
            // an unnecessary round-trip for a SecondaryCiks-only mutation.
            await state.CommonStockRepository.SaveChanges();
            if (transaction != null)
                await transaction.CommitAsync(state.CancellationToken);
            committed = true;
            state.SecondaryCikToParent[canonicalIncomingCik] = incumbent;

            // Same signal the operator attach publishes (root bus, after the commit):
            // without it the financial-facts checkpoint is never reset, so the newly
            // attached CIK's older facts are skipped until the primary next files.
            await _bus.Publish(
                new StockSecondaryCikAttached(
                    incumbent.Id,
                    UsEquityDirectory.MainLine(incumbent).Ticker,
                    incoming.Cik
                )
            );

            _logger.LogInformation(
                "Attached subsidiary CIK {Cik} ({Name}) to parent {Ticker} (CIK: {ParentCik})",
                incoming.Cik,
                incoming.Name,
                ticker,
                incumbent.Cik
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!committed && transaction != null)
                await transaction.RollbackAsync();
            _logger.LogError(
                ex,
                "Error resolving ticker collision for {Ticker} between CIKs {IncomingCik} and {IncumbentCik}",
                ticker,
                incoming.Cik,
                incumbent.Cik
            );
            await ReportError(
                "CompanySync.ResolveTickerCollision",
                ex,
                $"ticker: {ticker}, incoming: {incoming.Cik}, incumbent: {incumbent.Cik}"
            );
        }
        finally
        {
            if (!committed)
            {
                incumbent.SecondaryCiks = previousSecondaryCiks;
                snapshot?.Restore();
            }
        }
    }

    private async Task<bool> ShouldIncumbentWin(CompanyInfo incoming, EquityIssuer incumbent)
    {
        var incomingMeta = await _secEdgarClient.GetCompanyMetadata(incoming.Cik);
        var incumbentMeta = await _secEdgarClient.GetCompanyMetadata(incumbent.Cik);

        // Without authoritative metadata for either side we have no evidence to override
        // the existing assignment — keep the incumbent. Log so operators can investigate
        // patterns of malformed SEC responses that silently force the fallback path.
        if (incomingMeta == null || incumbentMeta == null)
        {
            _logger.LogWarning(
                "Cannot resolve ticker collision deterministically — metadata missing for {MissingSide}: "
                    + "incoming CIK {IncomingCik}, incumbent CIK {IncumbentCik}. Defaulting to incumbent.",
                incomingMeta == null && incumbentMeta == null ? "both"
                    : incomingMeta == null ? "incoming"
                    : "incumbent",
                incoming.Cik,
                incumbent.Cik
            );
            return true;
        }

        if (incomingMeta.IsListed != incumbentMeta.IsListed)
            return incumbentMeta.IsListed;
        if (incomingMeta.IsOperatingCompany != incumbentMeta.IsOperatingCompany)
            return incumbentMeta.IsOperatingCompany;

        return ParseCik(incumbent.Cik) <= ParseCik(incoming.Cik);
    }

    private static long ParseCik(string cik)
    {
        return long.TryParse(cik, out var n) ? n : long.MaxValue;
    }

    private static string NormalizeCompanyName(string name) => CompanyNameCasing.Normalize(name);

    // Subsidiaries we already decided about: each entry maps a subsidiary CIK to
    // its parent stock. Incoming SEC entries whose CIK appears here are silently
    // skipped — without this filter every sync would re-evaluate the collision
    // and re-log the warning. Built defensively to survive a data anomaly
    // (the same subsidiary CIK attached to two parents) rather than throwing.
    private Dictionary<string, EquityIssuer> BuildSecondaryCikToParent(
        List<EquityIssuer> allExistingStocks
    )
    {
        var secondaryCikToParent = new Dictionary<string, EquityIssuer>();
        foreach (EquityIssuer stock in allExistingStocks)
        {
            foreach (var subCik in stock.SecondaryCiks)
            {
                var canonicalCik = CikNormalizer.Canonicalize(subCik);
                if (canonicalCik == null)
                    continue;

                if (!secondaryCikToParent.TryAdd(canonicalCik, stock))
                {
                    _logger.LogWarning(
                        "Subsidiary CIK {Cik} is attached to multiple parents ({ExistingParent} and {DuplicateParent}); "
                            + "keeping {ExistingParent}. Manual cleanup required.",
                        subCik,
                        UsEquityDirectory.MainLine(secondaryCikToParent[canonicalCik]).Ticker,
                        UsEquityDirectory.MainLine(stock).Ticker,
                        UsEquityDirectory.MainLine(secondaryCikToParent[canonicalCik]).Ticker
                    );
                }
            }
        }
        return secondaryCikToParent;
    }

    // Test seam: the memo is static (it must outlive the per-cycle service), so
    // suites that exercise the refill path reset it to stay order-independent.
    internal static void ClearBlankWebsiteMemoForTests() => BlankWebsiteCheckedAt.Clear();

    private static bool ShouldAttemptWebsiteFetch(string cik) =>
        !BlankWebsiteCheckedAt.TryGetValue(cik, out var checkedAt)
        || DateTime.UtcNow - checkedAt >= BlankWebsiteRecheckInterval;

    private async Task<string> FetchWebsite(string cik)
    {
        try
        {
            var metadata = await _secEdgarClient.GetCompanyMetadata(cik);
            var website = metadata?.Website?.Trim();
            if (IssuerWebsitePolicy.IsSharedPlatform(website))
                website = null;
            // Normalise the SEC's usual blank answer to null so it is stored as "still
            // missing" rather than masquerading as a captured website. Remember blanks
            // so the next cycles skip the request until the recheck interval elapses.
            if (string.IsNullOrEmpty(website))
            {
                BlankWebsiteCheckedAt[cik] = DateTime.UtcNow;
                return null;
            }

            BlankWebsiteCheckedAt.TryRemove(cik, out _);
            return website;
        }
        catch (HttpRequestException ex)
        {
            // Transient: leave the memo untouched so the next cycle retries.
            _logger.LogWarning(ex, "Failed to fetch website for CIK {Cik}, skipping", cik);
            return null;
        }
    }

    private const string TickerPlaceholderPrefix = "Company with tickers: ";

    private static EquityIssuer BuildCommonStock(
        CompanyInfo secCompany,
        string primaryTicker,
        List<string> secondaryTickers,
        string website = null
    )
    {
        var issuer = new EquityIssuer
        {
            Name = NormalizeCompanyName(secCompany.Name),
            Cik = secCompany.Cik,
            Website = website,
        };
        UsEquityDirectory.ReplaceDirectorySymbols(
            issuer,
            primaryTicker,
            secondaryTickers,
            activate: true
        );
        return issuer;
    }

    private static void DetachFailedNewStock(DbContext dbContext, EquityIssuer candidateStock)
    {
        if (dbContext == null || candidateStock == null)
            return;
        if (candidateStock.Presentation != null)
            dbContext.Entry(candidateStock.Presentation).State = EntityState.Detached;
        foreach (var security in candidateStock.Securities)
        {
            foreach (var listing in security.Listings)
                dbContext.Entry(listing).State = EntityState.Detached;
            dbContext.Entry(security).State = EntityState.Detached;
        }
        dbContext.Entry(candidateStock).State = EntityState.Detached;
    }

    private static async Task<HashSet<Guid>> FindIssuerIdsByCik(
        string canonicalCik,
        string rawCik,
        StockSyncState state
    )
    {
        if (canonicalCik == null || state.CommonStockRepository == null)
            return [];
        var padded10 = canonicalCik.PadLeft(10, '0');
        var candidates = Enumerable
            .Range(
                canonicalCik.Length,
                Math.Max(0, CikNormalizer.MaxLength - canonicalCik.Length + 1)
            )
            .Select(length => canonicalCik.PadLeft(length, '0'))
            .Append(rawCik?.Trim())
            .Where(cik => !string.IsNullOrEmpty(cik))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var trimmedRaw = rawCik?.Trim() ?? canonicalCik;
        var ids = await state
            .CommonStockRepository.GetIssuerRows()
            .AsNoTracking()
            .Where(issuer =>
                issuer.Cik != null && candidates.Contains(issuer.Cik)
                || issuer.SecondaryCiks.Contains(trimmedRaw)
                || issuer.SecondaryCiks.Contains(canonicalCik)
                || issuer.SecondaryCiks.Contains(padded10)
            )
            .Select(issuer => issuer.Id)
            .ToListAsync(state.CancellationToken);
        return ids.ToHashSet();
    }

    internal static List<string> MergeSecondaryTickers(
        string primaryTicker,
        IEnumerable<string> secTickers,
        IEnumerable<string> referenceTickers
    )
    {
        return (secTickers ?? [])
            .Concat(referenceTickers ?? [])
            .Select(TickerNormalizer.NormalizeListed)
            .Where(ticker => ticker != null)
            .Where(ticker =>
                !string.Equals(ticker, primaryTicker, StringComparison.OrdinalIgnoreCase)
            )
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(ticker => ticker, StringComparer.Ordinal)
            .ToList();
    }

    private static bool HasReferenceCoverage(EquityIssuer stock) =>
        stock
            .Securities.SelectMany(security => security.Listings)
            .Any(listing =>
                listing.MarketCountryCode == "US"
                && listing.IsReferenceListed
                && listing.Active
                && listing.Ticker == UsEquityDirectory.MainLine(stock).Ticker
            );

    private static void AddAndTrack(
        EquityIssuer newStock,
        string cik,
        string primaryTicker,
        StockSyncState state
    )
    {
        var canonicalCik = CikNormalizer.Canonicalize(cik);
        if (canonicalCik != null)
            state.ExistingCiks.Add(canonicalCik);
        state.ExistingPrimaryTickers.Add(primaryTicker);
        state.ExistingStocks.Add(newStock);
        state.PrimaryTickerToStock[primaryTicker] = newStock;
    }

    private static void ValidateRetirableIncumbent(
        EquityIssuer lockedStock,
        string expectedCik,
        string expectedTicker
    )
    {
        if (
            !string.Equals(lockedStock.Cik, expectedCik, StringComparison.Ordinal)
            || !string.Equals(
                UsEquityDirectory.MainLine(lockedStock)?.Ticker,
                expectedTicker,
                StringComparison.Ordinal
            )
        )
        {
            throw new DbUpdateConcurrencyException(
                $"CommonStock {lockedStock.Id} changed before its obsolete-row retirement."
            );
        }

        if (HasReferenceCoverage(lockedStock))
        {
            throw new DbUpdateConcurrencyException(
                "The incumbent listing gained reference coverage before retirement."
            );
        }
    }

    private static void UntrackRetiredStock(
        EquityIssuer stock,
        string retiredTicker,
        StockSyncState state
    )
    {
        var canonicalCik = CikNormalizer.Canonicalize(stock.Cik);
        if (canonicalCik != null)
            state.ExistingCiks.Remove(canonicalCik);
        var ticker = retiredTicker ?? UsEquityDirectory.MainLine(stock)?.Ticker;
        if (ticker != null)
        {
            state.ExistingPrimaryTickers.Remove(ticker);
            if (
                state.PrimaryTickerToStock.TryGetValue(ticker, out EquityIssuer mapped)
                && mapped.Id == stock.Id
            )
                state.PrimaryTickerToStock.Remove(ticker);
        }
        state.ExistingStocks.Remove(stock);
    }

    // A recycled ticker ends the live designation, not the old issuer's identity. Retain the row
    // and every exact price/holding FK; the authoritative inactive directory fills DelistedOn
    // before any historical backfill is attempted.
    private static void WithdrawObsoleteDirectoryClaims(EquityIssuer issuer)
    {
        var mainLineId = UsEquityDirectory.MainLine(issuer)?.Id;
        foreach (
            var listing in issuer
                .Securities.SelectMany(security => security.Listings)
                .Where(listing =>
                    listing.MarketCountryCode == "US"
                    && (listing.IsDirectoryListed || listing.Id == mainLineId)
                )
        )
        {
            listing.IsDirectoryListed = false;
            if (listing.IsReferenceListed)
                continue;
            DeactivateDirectoryClaim(listing);
        }
    }

    private Task ReportError(string operation, Exception ex, string context) =>
        _errorReporter.Report(ErrorSource.DocumentScraper, operation, ex, context);

    private class StockSyncState
    {
        public CancellationToken CancellationToken { get; init; } = CancellationToken.None;
        public HashSet<(Guid EquityIssuerId, string Ticker)> SuppressedClaims { get; set; } = [];
        public List<EquityIssuer> AllExistingStocks { get; init; } = [];
        public HashSet<string> SecCiks { get; init; }
        public List<EquityIssuer> ExistingStocks { get; init; }
        public List<EquityIssuer> DepartedRegistrants { get; init; } = [];
        public HashSet<string> ExistingCiks { get; init; }
        public HashSet<string> ExistingPrimaryTickers { get; init; }
        public Dictionary<string, EquityIssuer> PrimaryTickerToStock { get; init; }
        public Dictionary<string, EquityIssuer> SecondaryCikToParent { get; init; }
        public Dictionary<
            string,
            IReadOnlyDictionary<string, ListedSecurityType>
        > FiledSecurityTypesByCik { get; init; } = [];
        public Dictionary<
            Guid,
            List<IssuerCoverNameChange>
        > CoverNameChangesByIssuerId { get; init; } = [];
        public EquityIssuerRepository CommonStockRepository { get; init; }
        public EquityIdentityManager CommonStockManager { get; init; }
        public DbContext DbContext { get; init; }

        // Canonical CIK -> the issuer stored under it when the cycle began.
        public Dictionary<string, Guid> IssuerIdByCik { get; init; } = [];

        // Canonical CIK -> symbols remaining after ended-fund-series filtering, before suppression.
        public Dictionary<string, List<string>> EligibleTickersByCik { get; } =
            new(StringComparer.Ordinal);

        // Exact dash-form ticker -> issuers whose active US listing held it when the cycle began.
        public Dictionary<string, HashSet<Guid>> UsClaimants { get; init; } = [];

        public Dictionary<Guid, List<RegisteredSymbol>> RegisteredSymbolsByIssuer { get; } = [];

        // Issuer -> symbols its own ended fund series gave up; read once per run, when first needed.
        public Dictionary<Guid, HashSet<string>> GivenUpTickers { get; set; }
    }
}
