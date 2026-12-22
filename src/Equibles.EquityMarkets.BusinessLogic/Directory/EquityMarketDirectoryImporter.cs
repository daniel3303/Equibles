using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Identity;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gleif.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// One pass over a market: the venue's directory is reconciled whole, then each row the gate confirms as the
// market's own share listing, or as a line its company requested beside the share's other markets or where the store
// holds it nowhere else, is verified against the source product and GLEIF before it becomes a listing. A venue's
// exchange-traded products take a second pass of their own, admitted on every venue that lists them.
[Service]
public class EquityMarketDirectoryImporter(
    IEnumerable<IEquityMarketDirectorySource> sources,
    IEnumerable<IExchangeTradedProductDirectorySource> productSources,
    GleifIdentityClient gleifClient,
    EquityDirectoryIdentityImporter identityImporter,
    EquityDirectorySnapshotManager snapshotManager,
    IServiceScopeFactory scopeFactory,
    ILogger<EquityMarketDirectoryImporter> logger
)
{
    internal static readonly TimeSpan ReverificationInterval = TimeSpan.FromDays(30);

    public async Task<EquityMarketDirectoryImportResult> Import(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        var source =
            sources.FirstOrDefault(candidate =>
                candidate.SourceKey == market.DirectorySource && candidate.Supports(market)
            )
            ?? throw new InvalidOperationException(
                $"No directory source serves {market.Code} ({market.DirectorySource ?? "none"})."
            );
        return await ImportRows(
            market,
            source.SourceKey,
            products: false,
            token => source.Capture(market, token),
            (row, firds, token) => source.Resolve(market, row, firds, token),
            cancellationToken
        );
    }

    // Whether the market's venue publishes a list of exchange-traded products a pass reads.
    public bool HasProductSource(EquityMarket market) =>
        market != null && productSources.Any(candidate => candidate.Supports(market));

    public async Task<EquityMarketDirectoryImportResult> ImportExchangeTradedProducts(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        var serving = productSources.Where(candidate => candidate.Supports(market)).ToList();
        if (serving.Count == 0)
            throw new InvalidOperationException(
                $"No exchange-traded product source serves {market.Code}."
            );
        // A venue may publish its funds and its commodities and notes as separate lists; each is its own source and
        // snapshot, revoking only its own lines, and the pass reports their sum.
        var total = new EquityMarketDirectoryImportResult();
        foreach (var source in serving)
        {
            var result = await ImportRows(
                market,
                source.SourceKey,
                products: true,
                token => source.CaptureProducts(market, token),
                (row, firds, token) => source.Resolve(market, row, firds, token),
                cancellationToken
            );
            total.Listings += result.Listings;
            total.Imported += result.Imported;
            total.Current += result.Current;
            total.Skipped += result.Skipped;
            total.Excluded += result.Excluded;
            total.Failed += result.Failed;
            total.Error ??= result.Error;
        }
        return total;
    }

    private async Task<EquityMarketDirectoryImportResult> ImportRows(
        EquityMarket market,
        string sourceKey,
        bool products,
        Func<CancellationToken, Task<EquityMarketDirectorySnapshot>> capture,
        Func<
            EquityMarketDirectoryRow,
            FirdsInstrumentRecord,
            CancellationToken,
            Task<EquityMarketDirectoryProduct>
        > resolve,
        CancellationToken cancellationToken
    )
    {
        var result = new EquityMarketDirectoryImportResult();
        using (var scope = scopeFactory.CreateScope())
        {
            var runs = scope.ServiceProvider.GetRequiredService<FirdsImportRunRepository>();
            // Funds come from FIRDS's collective-investment files, commodities and notes from its equity files.
            if (
                !await runs.HasFullImport(
                    market.FirdsAuthority,
                    cancellationToken: cancellationToken
                )
                || products
                    && !await runs.HasFullImport(market.FirdsAuthority, 'C', cancellationToken)
            )
            {
                result.Error = "FIRDS universe is not loaded yet; the directory pass waits for it.";
                return result;
            }
        }
        var snapshot = await capture(cancellationToken);
        result.Listings = snapshot.Rows.Count;
        result.Excluded = snapshot.Excluded;
        var ended = products
            ? await EndedCommoditiesAndNotes(market, snapshot.Rows, cancellationToken)
            : [];
        var snapshotId = await snapshotManager.Reconcile(
            new EquityDirectorySnapshotInput
            {
                Source = sourceKey,
                EvidenceSource = snapshot.EvidenceSource,
                SourceRecordKey = snapshot.SourceUrl.AbsoluteUri,
                PayloadJson = snapshot.PayloadJson,
                ObservedAt = snapshot.CapturedAt,
                MarketCountryCode = market.CountryCode,
                MarketIdentifierCodes = market.MarketIdentifierCodes,
                ExchangeTradedProducts = products,
                ProvesNoListing = snapshot.ProvesNoListing,
                ExtendedSessionMarketIdentifierCodes = EquityMarketCatalog.ExtendedSessionCodes,
                MarketCurrencies = EquityMarketCatalog.MarketCurrencies,
                Listings = snapshot
                    .Rows.Where(row => !ended.Contains(row.Isin))
                    .Select(ListingKey)
                    .ToList(),
            },
            cancellationToken
        );
        foreach (var row in snapshot.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTime.UtcNow;
            FirdsInstrumentRecord firds;
            List<FirdsInstrumentRecord> lines = null;
            var requestedLine = false;
            using (var scope = scopeFactory.CreateScope())
            {
                var records =
                    scope.ServiceProvider.GetRequiredService<FirdsInstrumentRecordRepository>();
                if (products)
                {
                    firds = await records.GetLiveProduct(
                        row.Isin,
                        market.FirdsAuthority,
                        market.FirdsVenueCodes,
                        now,
                        row.ListedAsCommodityOrNote,
                        cancellationToken
                    );
                    if (!EquityMarketDirectoryGate.IsExchangeTradedProductLine(market, row, firds))
                    {
                        result.Skipped++;
                        continue;
                    }
                }
                else
                {
                    firds = await records.GetLiveShare(
                        row.Isin,
                        market.FirdsAuthority,
                        market.FirdsVenueCodes,
                        now,
                        cancellationToken
                    );
                    // The share's other lines matter only once the relevant venue alone refuses it.
                    if (firds != null && !EquityMarketDirectoryGate.IsHomeShare(market, row, firds))
                        lines = await records.GetLiveShareLines(row.Isin, now, cancellationToken);
                    if (!EquityMarketDirectoryGate.IsHomeShare(market, row, firds, lines))
                    {
                        // The store is read only for a refused row the register admits as the company's own request.
                        requestedLine =
                            EquityMarketDirectoryGate.IsRequestedLine(market, row, firds, lines)
                            && (
                                await IsShareHeldOnAnotherMarket(
                                    scope.ServiceProvider,
                                    market,
                                    row.Isin,
                                    cancellationToken
                                )
                                || EquityMarketDirectoryGate.IsUnhomedRequestedLine(
                                    market,
                                    row,
                                    firds,
                                    lines
                                )
                                    && !await IsHeldOnAnotherMarket(
                                        scope.ServiceProvider,
                                        market,
                                        row.Isin,
                                        firds.Lei,
                                        cancellationToken
                                    )
                            );
                        if (!requestedLine)
                        {
                            result.Skipped++;
                            continue;
                        }
                        result.Requested++;
                    }
                }
                if (
                    await IsCurrent(
                        scope.ServiceProvider,
                        market,
                        sourceKey,
                        row,
                        firds.Lei,
                        now,
                        cancellationToken
                    )
                )
                {
                    result.Current++;
                    continue;
                }
            }
            // Bounds a wedged row; the source and GLEIF clients carry their own two-minute budgets, and a
            // throttled GLEIF lookup waits out the shared pace and its retries before it resolves.
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                var product = await resolve(row, firds, attempt.Token);
                var issuer = await gleifClient.GetIssuerForIsin(row.Isin, attempt.Token);
                DisputedIssuerEvidence disputed = null;
                if (
                    issuer.LegalEntityIdentifier == null
                    && InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
                )
                {
                    using var scope = scopeFactory.CreateScope();
                    disputed = await DisputedIssuer(
                        scope.ServiceProvider,
                        firds,
                        now,
                        attempt.Token
                    );
                }
                var issuerLei = disputed?.IssuerLine.Lei ?? firds.Lei;
                var firdsIssuer =
                    issuer.LegalEntityIdentifier == null
                    && InternationalSecurityIdentifiers.IsValidLei(issuerLei)
                        ? await gleifClient.GetIssuerForLei(issuerLei, attempt.Token)
                        : null;
                // A UCITS sub-fund: GLEIF maps its ISIN to the umbrella company while FIRDS names the fund itself.
                string umbrella = null;
                GleifIssuerIdentity subFund = null;
                if (
                    products
                    && firdsIssuer == null
                    && issuer.LegalEntityIdentifier != null
                    && InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
                    && issuer.LegalEntityIdentifier != firds.Lei
                )
                {
                    umbrella = await gleifClient.GetUmbrellaFundLei(firds.Lei, attempt.Token);
                    if (umbrella == issuer.LegalEntityIdentifier)
                        subFund = await gleifClient.GetIssuerForLei(firds.Lei, attempt.Token);
                }
                // A receipt a registrar keeps: GLEIF maps its ISIN to the registrar while FIRDS names the company.
                GleifIssuerIdentity receiptIssuer = null;
                ReceiptRegistrarEvidence registrar = null;
                if (
                    !products
                    && firdsIssuer == null
                    && issuer.LegalEntityIdentifier != null
                    && issuer.LegalEntityIdentifier != firds.Lei
                    && InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
                    && EquityMarketDirectoryGate.ShareKind(firds.Cfi)
                        == EquitySecurityKind.DepositaryReceipt
                )
                {
                    using var scope = scopeFactory.CreateScope();
                    var records =
                        scope.ServiceProvider.GetRequiredService<FirdsInstrumentRecordRepository>();
                    var evidence = new ReceiptRegistrarEvidence(
                        await records.GetRelevantVenueLines(
                            firds.Authority,
                            issuer.RelatedIsins,
                            now,
                            attempt.Token
                        ),
                        await records.GetReceiptIsins(firds.Lei, now, attempt.Token)
                    );
                    if (
                        EquityMarketDirectoryGate.IsReceiptKeptByARegistrar(
                            firds,
                            issuer,
                            evidence.RegisteredLines,
                            evidence.IssuerReceipts
                        )
                    )
                    {
                        registrar = evidence;
                        receiptIssuer = await gleifClient.GetIssuerForLei(firds.Lei, attempt.Token);
                    }
                }
                var input = CreateInput(
                    market,
                    sourceKey,
                    row,
                    product,
                    firds,
                    issuer,
                    firdsIssuer,
                    lines,
                    products,
                    subFund,
                    umbrella,
                    receiptIssuer,
                    registrar,
                    requestedLine,
                    disputed
                );
                input.DirectorySnapshotId = snapshotId;
                await identityImporter.ImportListing(input, attempt.Token);
                result.Imported++;
            }
            catch (OperationCanceledException exception)
                when (!cancellationToken.IsCancellationRequested)
            {
                result.Failed++;
                logger.LogWarning(
                    exception,
                    "{Market} identity lookup timed out for {Isin} on {Mic}; continuing with later records",
                    market.Code,
                    row.Isin,
                    row.MarketIdentifierCode
                );
            }
            catch (Exception exception)
                when (exception is InvalidDataException or HttpRequestException or JsonException)
            {
                result.Failed++;
                logger.LogWarning(
                    exception,
                    "{Market} directory identity remains unresolved for {Isin} on {Mic}",
                    market.Code,
                    row.Isin,
                    row.MarketIdentifierCode
                );
            }
        }
        logger.LogInformation(
            "{Market} {Kind} directory cycle complete ({Source}): {Imported} imported, {Current} current, {Requested} of them lines their company requested on a market that does not home the share, {Skipped} refused by the gate, {Failed} unresolved, {Excluded} lines the source could not carry, {Total} source listings",
            market.Code,
            products ? "product" : "share",
            sourceKey,
            result.Imported,
            result.Current,
            result.Requested,
            result.Skipped,
            result.Failed,
            result.Excluded,
            result.Listings
        );
        return result;
    }

    // The exchange republishes its commodity and note list only now and then, so it can name a line for weeks after the
    // register ended it. Such a line is withdrawn on the register's word: it holds the ISIN on the market, none of it live.
    private async Task<HashSet<string>> EndedCommoditiesAndNotes(
        EquityMarket market,
        IReadOnlyCollection<EquityMarketDirectoryRow> rows,
        CancellationToken cancellationToken
    )
    {
        var isins = rows.Where(row => row.ListedAsCommodityOrNote)
            .Select(row => row.Isin)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (isins.Count == 0)
            return [];
        using var scope = scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<FirdsInstrumentRecordRepository>()
            .GetEndedIsins(
                isins,
                market.FirdsAuthority,
                market.FirdsVenueCodes,
                DateTime.UtcNow,
                cancellationToken
            );
    }

    // A line the source identifies apart from its ISIN carries its currency too, which the snapshot checks against the
    // listing it is bound to; the same token and resolver CreateInput uses, so a bound line never reads as moved.
    internal static EquityDirectoryListingKey ListingKey(EquityMarketDirectoryRow row) =>
        row.SourceListingIdentifier == null
            ? new(row.Isin, row.MarketIdentifierCode, row.Symbol)
            : new(
                row.Isin,
                row.MarketIdentifierCode,
                row.Symbol,
                EquityQuotationUnits.TryResolve(row.ReportedCurrency, out var currency, out _)
                    ? currency
                    : null,
                row.SourceSecurityIdentifier,
                row.SourceListingIdentifier
            );

    // Whether the store holds this same share on another market, the US included: the requested line then joins that
    // security as one more listing, and the line already held keeps the company's presentation. A company held only under
    // another security never counts, since a second share would arrive without its home line.
    internal static Task<bool> IsShareHeldOnAnotherMarket(
        IServiceProvider services,
        EquityMarket market,
        string isin,
        CancellationToken cancellationToken
    )
    {
        var codes = market.MarketIdentifierCodes.ToArray();
        return services
            .GetRequiredService<EquityListingRepository>()
            .GetAll()
            .AnyAsync(
                listing =>
                    listing.Active
                    && listing.Security.Isin == isin
                    && !codes.Contains(listing.MarketIdentifierCode),
                cancellationToken
            );
    }

    // Whether the store holds the company on another market: an active listing outside this market's venues of a security
    // with this ISIN, or of an issuer with the register's LEI. The row's own listing is on this market, so it never
    // counts and every later pass answers the same; the first market to admit an unheld company keeps it. A listing on a
    // market that allows requested lines elsewhere never counts either.
    internal static Task<bool> IsHeldOnAnotherMarket(
        IServiceProvider services,
        EquityMarket market,
        string isin,
        string lei,
        CancellationToken cancellationToken
    )
    {
        string[] codes =
        [
            .. market.MarketIdentifierCodes,
            .. EquityMarketCatalog.CodesAllowingRequestedLinesElsewhere,
        ];
        var byLei = InternationalSecurityIdentifiers.IsValidLei(lei);
        return services
            .GetRequiredService<EquityListingRepository>()
            .GetAll()
            .AnyAsync(
                listing =>
                    listing.Active
                    && !codes.Contains(listing.MarketIdentifierCode)
                    && (
                        listing.Security.Isin == isin
                        || byLei && listing.Security.Issuer.LegalEntityIdentifier == lei
                    ),
                cancellationToken
            );
    }

    // Where GLEIF maps an ISIN to no issuer, registers can file it under different LEIs: the issuer a verified listing holds
    // the security under stands when another register names it, since one register alone never proves another company.
    internal static async Task<DisputedIssuerEvidence> DisputedIssuer(
        IServiceProvider services,
        FirdsInstrumentRecord firds,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var verified = await services
            .GetRequiredService<EquityListingRepository>()
            .GetAll()
            .Where(listing =>
                listing.IdentityState == EquityIdentityState.Verified
                && listing.Security.Isin == firds.Isin
                && listing.Security.Issuer.LegalEntityIdentifier != null
            )
            .Select(listing => new
            {
                listing.Security.EquityIssuerId,
                listing.Security.Issuer.LegalEntityIdentifier,
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (verified == null || verified.LegalEntityIdentifier == firds.Lei)
            return null;
        var line = await services
            .GetRequiredService<FirdsInstrumentRecordRepository>()
            .GetLive(now)
            .Where(row =>
                row.Isin == firds.Isin
                && row.Authority != firds.Authority
                && row.Lei == verified.LegalEntityIdentifier
            )
            .OrderBy(row => row.Authority)
            .ThenBy(row => row.Mic)
            .FirstOrDefaultAsync(cancellationToken);
        return line == null ? null : new DisputedIssuerEvidence(line, verified.EquityIssuerId);
    }

    // A verified listing whose directory row is unchanged is re-verified monthly, not daily: GLEIF and the
    // product page are the expensive calls, and a changed symbol, ISIN, venue or URL always re-verifies.
    private static async Task<bool> IsCurrent(
        IServiceProvider services,
        EquityMarket market,
        string sourceKey,
        EquityMarketDirectoryRow row,
        string firdsLei,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var listings = services.GetRequiredService<EquityListingRepository>();
        var url = row.SourceUrl.AbsoluteUri;
        var directoryName = row.Name?.Trim();
        var canResolveLei = InternationalSecurityIdentifiers.IsValidLei(firdsLei);
        var verified = await listings
            .GetAll()
            .Where(listing =>
                listing.Active
                && listing.IdentityState == EquityIdentityState.Verified
                && listing.MarketIdentifierCode == row.MarketIdentifierCode
                && listing.Ticker == row.Symbol
                && listing.Security.Isin == row.Isin
                && (!canResolveLei || listing.Security.Issuer.LegalEntityIdentifier != null)
                && listing.IdentitySourceUrl == url
            )
            .Select(listing => new { listing.Security.Issuer.NameAliases })
            .FirstOrDefaultAsync(cancellationToken);
        if (
            verified == null
            || directoryName != null
                && !verified.NameAliases.Contains(directoryName, StringComparer.OrdinalIgnoreCase)
        )
            return false;
        var evidence = services.GetRequiredService<EquityDirectorySourceRecordRepository>();
        var lastCapture = await evidence
            .GetAll()
            .Where(record => record.Source == sourceKey && record.SourceRecordKey == url)
            .MaxAsync(record => (DateTime?)record.CapturedAt, cancellationToken);
        if (lastCapture == null || lastCapture <= now - ReverificationInterval)
            return false;
        // A regular line re-imports while its share is still presented on an extended-session line.
        if (
            market.ExtendedSessionCodes.Count == 0
            || market.IsExtendedSession(row.MarketIdentifierCode)
        )
            return true;
        var sessionCodes = market.ExtendedSessionCodes.ToArray();
        return !await listings
            .GetAll()
            .AnyAsync(
                listing =>
                    listing.Presentation != null
                    && listing.Security.Isin == row.Isin
                    && sessionCodes.Contains(listing.MarketIdentifierCode),
                cancellationToken
            );
    }

    internal static EquityDirectoryListingInput CreateInput(
        EquityMarket market,
        string sourceKey,
        EquityMarketDirectoryRow row,
        EquityMarketDirectoryProduct product,
        FirdsInstrumentRecord firds,
        GleifIssuerIdentity issuer,
        GleifIssuerIdentity firdsIssuer = null,
        IReadOnlyCollection<FirdsInstrumentRecord> firdsLines = null,
        bool exchangeTradedProduct = false,
        GleifIssuerIdentity subFund = null,
        string subFundUmbrella = null,
        GleifIssuerIdentity receiptIssuer = null,
        ReceiptRegistrarEvidence registrar = null,
        bool requestedLine = false,
        DisputedIssuerEvidence disputed = null
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(firds);
        ArgumentNullException.ThrowIfNull(issuer);
        // Another register's line of this ISIN decides the issuer only in GLEIF's absence and against the line's own.
        if (
            disputed != null
            && (
                firdsIssuer == null
                || disputed.IssuerLine.Isin != row.Isin
                || disputed.IssuerLine.Authority == firds.Authority
                || !InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
                || disputed.IssuerLine.Lei == firds.Lei
            )
        )
            throw new InvalidDataException(
                "A disputed issuer requires another register naming the issuer the security is verified under."
            );
        var issuerLei = disputed?.IssuerLine.Lei ?? firds.Lei;
        if (
            firdsIssuer != null
            && (
                issuer.LegalEntityIdentifier != null
                || issuer.RelatedIsins.Count != 0
                || !InternationalSecurityIdentifiers.IsValidLei(issuerLei)
                || firdsIssuer.RequestedLei != issuerLei
                || firdsIssuer.LegalEntityIdentifier != issuerLei
                || firdsIssuer.RequestedIsin != null
                || firdsIssuer.RelatedIsins.Count != 0
            )
        )
            throw new InvalidDataException(
                "FIRDS issuer recovery requires an exact independently confirmed LEI."
            );
        // The fund FIRDS names is the issuer only when GLEIF places it under the umbrella its ISIN maps to.
        if (
            subFund != null
            && (
                !exchangeTradedProduct
                || firdsIssuer != null
                || !InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
                || subFund.RequestedLei != firds.Lei
                || subFund.LegalEntityIdentifier != firds.Lei
                || issuer.LegalEntityIdentifier == null
                || issuer.LegalEntityIdentifier == firds.Lei
                || subFundUmbrella != issuer.LegalEntityIdentifier
            )
        )
            throw new InvalidDataException(
                "A sub-fund issuer requires the fund FIRDS names under the umbrella GLEIF maps the ISIN to."
            );
        // The company FIRDS names is a receipt's issuer only where the register proves that GLEIF maps the ISIN to the
        // registrar keeping it, and GLEIF confirms that exact company.
        if (
            receiptIssuer != null
            && (
                exchangeTradedProduct
                || firdsIssuer != null
                || subFund != null
                || registrar == null
                || receiptIssuer.RequestedLei != firds.Lei
                || receiptIssuer.LegalEntityIdentifier != firds.Lei
                || receiptIssuer.RequestedIsin != null
                || receiptIssuer.RelatedIsins.Count != 0
                || !EquityMarketDirectoryGate.IsReceiptKeptByARegistrar(
                    firds,
                    issuer,
                    registrar.RegisteredLines,
                    registrar.IssuerReceipts
                )
            )
        )
            throw new InvalidDataException(
                "A receipt issuer requires the company FIRDS names beside a registrar GLEIF maps the ISIN to."
            );
        var confirmedIssuer = subFund ?? receiptIssuer ?? firdsIssuer ?? issuer;
        if (
            row.SourceUrl == null
            || product.SourceUrl != row.SourceUrl
            || issuer.RequestedIsin != row.Isin
            // An identified line is keyed on the currency its row states, so its product may not quote another.
            || row.SourceListingIdentifier != null
                && product.ReportedCurrency != null
                && product.ReportedCurrency != row.ReportedCurrency
            || (
                exchangeTradedProduct
                    ? requestedLine
                        || !EquityMarketDirectoryGate.IsExchangeTradedProductLine(
                            market,
                            row,
                            firds
                        )
                : requestedLine
                    ? !EquityMarketDirectoryGate.IsRequestedLine(market, row, firds, firdsLines)
                : !EquityMarketDirectoryGate.IsHomeShare(market, row, firds, firdsLines)
            )
        )
            throw new InvalidDataException(
                "Directory identity sources disagree on the requested security."
            );
        if (
            confirmedIssuer.LegalEntityIdentifier != null
            && (
                confirmedIssuer.EntityStatus != "ACTIVE"
                || confirmedIssuer.RegistrationStatus is not ("ISSUED" or "LAPSED")
            )
        )
            throw new InvalidDataException("GLEIF issuer is not a current legal identity.");
        if (
            confirmedIssuer.LegalEntityIdentifier != null
            && issuerLei != null
            && confirmedIssuer.LegalEntityIdentifier != issuerLei
        )
            throw new InvalidDataException("FIRDS and GLEIF disagree on the security's issuer.");
        var token = product.ReportedCurrency ?? row.ReportedCurrency;
        var quoted = EquityQuotationUnits.TryResolve(token, out var currency, out var multiplier);
        return new EquityDirectoryListingInput
        {
            Source = sourceKey,
            // A source keyed on its register's LEI is keyed on the one that decided, so the disputed LEI keeps naming only
            // the issuer it already names for the source.
            SourceIssuerIdentifier =
                disputed != null && product.SourceIssuerIdentifier == firds.Lei
                    ? issuerLei
                    : product.SourceIssuerIdentifier,
            // The write refuses the row unless the security still resolves to the issuer the evidence names.
            ProvenIssuerId = disputed?.IssuerId,
            SourceSecurityIdentifier = row.SourceSecurityIdentifier,
            SourceListingIdentifier = row.SourceListingIdentifier,
            IssuerName = confirmedIssuer.LegalName ?? product.Name ?? row.Name,
            IssuerNameAliases = new[] { row.Name, product.Name }
                .Concat(product.NameAliases)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToList(),
            LegalEntityIdentifier = confirmedIssuer.LegalEntityIdentifier,
            // A fund issuer's GLEIF ISINs are its sibling funds (an umbrella lists every sub-fund), and a registrar's
            // are other companies' receipts, never this line's own securities, so such a line claims only its ISIN.
            RelatedIsins =
                firdsIssuer == null
                && subFund == null
                && receiptIssuer == null
                && !exchangeTradedProduct
                    ? issuer.RelatedIsins
                    : [row.Isin],
            Isin = row.Isin,
            Ticker = row.Symbol,
            MarketIdentifierCode = row.MarketIdentifierCode,
            MarketCountryCode = market.CountryCode,
            // A row the home rule admitted may take its company's presentation from a line of its share in another
            // country, such as a requested line admitted before this home market joined the catalog.
            HomeListing = !exchangeTradedProduct && !requestedLine,
            ExtendedSessionMarketIdentifierCodes = [.. EquityMarketCatalog.ExtendedSessionCodes],
            MarketCurrencies = new(EquityMarketCatalog.MarketCurrencies, StringComparer.Ordinal),
            TradingCurrency = quoted ? currency : null,
            QuoteUnitMultiplier = quoted ? multiplier : null,
            SecurityType = exchangeTradedProduct
                ? EquityMarketDirectoryGate.ProductKind(row, firds.Cfi)
                : EquityMarketDirectoryGate.ShareKind(firds.Cfi),
            SourceUrl = product.SourceUrl.AbsoluteUri,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    Market = market.Code,
                    Row = row,
                    Product = product.Evidence,
                    Firds = new
                    {
                        firds.Authority,
                        firds.Isin,
                        firds.Mic,
                        firds.Lei,
                        firds.Cfi,
                        firds.Currency,
                        firds.FullName,
                        firds.RelevantCompetentAuthority,
                        firds.RelevantTradingVenue,
                        firds.IssuerRequested,
                        firds.FirstTradeDate,
                        firds.TerminationDate,
                    },
                    Issuer = issuer,
                    FirdsIssuer = firdsIssuer,
                    SubFund = subFund,
                    SubFundUmbrella = subFundUmbrella,
                    ReceiptIssuer = receiptIssuer,
                    DisputedIssuerLine = disputed == null
                        ? null
                        : new
                        {
                            disputed.IssuerLine.Authority,
                            disputed.IssuerLine.Isin,
                            disputed.IssuerLine.Mic,
                            disputed.IssuerLine.Lei,
                            disputed.IssuerLine.Cfi,
                            disputed.IssuerLine.RelevantTradingVenue,
                        },
                    Registrar = registrar == null
                        ? null
                        : new
                        {
                            Lines = registrar.RegisteredLines.Select(line => new
                            {
                                line.Isin,
                                line.Mic,
                                line.Cfi,
                                line.Lei,
                            }),
                            registrar.IssuerReceipts,
                        },
                }
            ),
        };
    }
}
