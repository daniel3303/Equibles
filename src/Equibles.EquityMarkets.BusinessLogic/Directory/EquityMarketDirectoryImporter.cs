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
// market's own share listing, as a line its company requested beside the share's other markets or where the store
// holds it nowhere else, or as a second line of a share held on another market, is verified against the source product
// and GLEIF before it becomes a listing. A venue's exchange-traded products take a second pass of their own, admitted on
// every venue that lists them.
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

    private const string RefusedSecondLineSource = "second-line-gate-refusal";

    // New second lines one pass attempts: each takes a source page and a GLEIF request, and one pass must not hold the
    // market's other rows behind a market newly put on the list. Refused attempts count too, so an outage stays bounded.
    internal int MaxNewSecondLinesPerPass { get; set; } = 300;

    public bool HasDirectorySource(EquityMarket market) => FindSource(market) != null;

    public async Task<EquityMarketDirectoryImportResult> Import(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        var source =
            FindSource(market)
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

    private IEquityMarketDirectorySource FindSource(EquityMarket market) =>
        sources.FirstOrDefault(candidate =>
            candidate.SourceKey == market.DirectorySource && candidate.Supports(market)
        );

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
        var registerLed = !products && sourceKey == EquityMarketCatalog.RegisterDirectorySource;
        var snapshot = await capture(cancellationToken);
        result.Listings = snapshot.Rows.Count;
        result.Excluded = snapshot.Excluded;
        var ended = products
            ? await EndedCommoditiesAndNotes(market, snapshot.Rows, cancellationToken)
            : [];
        // A missing second statement says nothing about a register line's departure.
        Guid? snapshotId = registerLed
            ? null
            : await snapshotManager.Reconcile(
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
                    SecondLineMarketIdentifierCodes = market.SecondLineCodes,
                    ExtendedSessionMarketIdentifierCodes = EquityMarketCatalog.ExtendedSessionCodes,
                    MarketCurrencies = EquityMarketCatalog.MarketCurrencies,
                    Listings = snapshot
                        .Rows.Where(row => !ended.Contains(row.Isin))
                        .Select(ListingKey)
                        .ToList(),
                },
                cancellationToken
            );
        var preparer = new EquityMarketDirectoryRowPreparer(gleifClient, scopeFactory);
        var newSecondLines = 0;
        var standing =
            products || registerLed ? [] : await StandingSecondLines(market, cancellationToken);
        foreach (var row in snapshot.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTime.UtcNow;
            EquityMarketDirectoryAdmission admission;
            using (var scope = scopeFactory.CreateScope())
            {
                var records =
                    scope.ServiceProvider.GetRequiredService<FirdsInstrumentRecordRepository>();
                if (products)
                {
                    var product = await records.GetLiveProduct(
                        row.Isin,
                        market.FirdsAuthority,
                        market.FirdsVenueCodes,
                        now,
                        row.ListedAsCommodityOrNote,
                        cancellationToken
                    );
                    admission = EquityMarketDirectoryGate.IsExchangeTradedProductLine(
                        market,
                        row,
                        product
                    )
                        ? new EquityMarketDirectoryAdmission(product)
                        : null;
                }
                else
                    admission = await EquityMarketDirectoryRowPreparer.AdmitShare(
                        scope.ServiceProvider,
                        market,
                        row,
                        await records.GetLiveShare(
                            row.Isin,
                            market.FirdsAuthority,
                            market.FirdsVenueCodes,
                            now,
                            cancellationToken
                        ),
                        now,
                        cancellationToken
                    );
                // A register-led pass admits home lines only.
                if (
                    admission == null
                    || registerLed
                        && (
                            admission.Requested
                            || admission.SecondLineOf != null
                            || row.SourceListingIdentifier == null
                        )
                )
                {
                    if (standing.Contains((row.Isin, row.MarketIdentifierCode, row.Symbol)))
                        await WithdrawRefusedSecondLine(market, row, cancellationToken);
                    result.Skipped++;
                    continue;
                }
                if (admission.Requested)
                    result.Requested++;
                if (admission.SecondLineOf != null)
                    result.SecondLines++;
                if (
                    await IsCurrent(
                        scope.ServiceProvider,
                        market,
                        sourceKey,
                        row,
                        admission,
                        now,
                        cancellationToken
                    )
                )
                {
                    result.Current++;
                    continue;
                }
                if (
                    admission.SecondLineOf != null
                    && !await HoldsSecondLine(
                        scope.ServiceProvider,
                        row,
                        admission.SecondLineOf,
                        cancellationToken
                    )
                    && ++newSecondLines > MaxNewSecondLinesPerPass
                )
                {
                    result.SecondLines--;
                    result.Deferred++;
                    result.Skipped++;
                    continue;
                }
            }
            // Bounds a wedged row; the source and GLEIF clients carry their own two-minute budgets, and a
            // throttled GLEIF lookup waits out the shared pace and its retries before it resolves.
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                var input = await preparer.Prepare(
                    market,
                    sourceKey,
                    row,
                    await resolve(row, admission.Firds, attempt.Token),
                    admission,
                    products,
                    FirdsIssuerDisagreement.Enabled,
                    now,
                    attempt.Token,
                    snapshotId
                );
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
            "{Market} {Kind} directory cycle complete ({Source}): {Imported} imported, {Current} current, {Requested} of them lines their company requested on a market that does not home the share, {SecondLines} second lines of shares held on another market, {Skipped} refused by the gate or left for a later pass ({Deferred} second lines), {Failed} unresolved, {Excluded} lines the source could not carry, {Total} source listings",
            market.Code,
            products ? "product" : "share",
            sourceKey,
            result.Imported,
            result.Current,
            result.Requested,
            result.SecondLines,
            result.Skipped,
            result.Deferred,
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

    // The held shares a second line of this ISIN may join. A share the market already lists by a line of another standing,
    // or whose company is presented by a line here, has none, so an admission never turns such a line into a second line.
    internal static async Task<IReadOnlyCollection<EquitySecondLineAnchor>> SecondLineAnchors(
        IServiceProvider services,
        EquityMarket market,
        string isin,
        CancellationToken cancellationToken
    )
    {
        var codes = market.MarketIdentifierCodes.ToArray();
        return await services
            .GetRequiredService<EquityIssuerRepository>()
            .GetSecondLineAnchors(codes)
            .Where(security =>
                security.Isin == isin
                && !security.Listings.Any(listing =>
                    codes.Contains(listing.MarketIdentifierCode)
                    && (listing.Active && !listing.IsSecondLine || listing.Presentation != null)
                )
            )
            .Select(security => new EquitySecondLineAnchor(
                security.Id,
                security.Isin,
                security.Issuer.LegalEntityIdentifier,
                security.SecurityType
            ))
            .ToListAsync(cancellationToken);
    }

    private async Task<HashSet<(string Isin, string Mic, string Symbol)>> StandingSecondLines(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        var codes = market.MarketIdentifierCodes.ToArray();
        using var scope = scopeFactory.CreateScope();
        var lines = await scope
            .ServiceProvider.GetRequiredService<EquityListingRepository>()
            .GetAll()
            .Where(listing =>
                listing.Active
                && listing.IsSecondLine
                && codes.Contains(listing.MarketIdentifierCode)
            )
            .Select(listing => new
            {
                listing.Security.Isin,
                listing.MarketIdentifierCode,
                listing.Ticker,
            })
            .ToListAsync(cancellationToken);
        return lines
            .Select(line => (line.Isin, line.MarketIdentifierCode, line.Ticker))
            .ToHashSet();
    }

    // The snapshot keeps a second line whose share another market still holds, but only the gate reads the register and the
    // company's LEI: a line it would refuse today ends today.
    private async Task WithdrawRefusedSecondLine(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        CancellationToken cancellationToken
    )
    {
        var withdrawn = await snapshotManager.Withdraw(
            new EquityDirectoryWithdrawalInput
            {
                Source = RefusedSecondLineSource,
                SourceRecordKey = $"{row.Isin}-{row.MarketIdentifierCode}",
                PayloadJson = JsonSerializer.Serialize(
                    new
                    {
                        Market = market.Code,
                        row.Isin,
                        row.MarketIdentifierCode,
                        row.Symbol,
                        Reason = "The gate no longer admits the row as a second line.",
                    }
                ),
                MarketCountryCode = market.CountryCode,
                MarketIdentifierCode = row.MarketIdentifierCode,
                Isin = row.Isin,
                Ticker = row.Symbol,
                ExtendedSessionMarketIdentifierCodes = EquityMarketCatalog.ExtendedSessionCodes,
                MarketCurrencies = EquityMarketCatalog.MarketCurrencies,
            },
            cancellationToken
        );
        if (withdrawn)
            logger.LogInformation(
                "{Market}: second line {Symbol} of {Isin} withdrawn, the gate no longer admits it",
                market.Code,
                row.Symbol,
                row.Isin
            );
    }

    private static Task<bool> HoldsSecondLine(
        IServiceProvider services,
        EquityMarketDirectoryRow row,
        EquitySecondLineAnchor anchor,
        CancellationToken cancellationToken
    ) =>
        services
            .GetRequiredService<EquityListingRepository>()
            .GetAll()
            .AnyAsync(
                listing =>
                    listing.Active
                    && listing.IsSecondLine
                    && listing.EquitySecurityId == anchor.SecurityId
                    && listing.MarketIdentifierCode == row.MarketIdentifierCode,
                cancellationToken
            );

    // Whether the store holds this same share on another market, the US included: the requested line then joins that
    // security as one more listing, and the line already held keeps the company's presentation. A company held only under
    // another security never counts, since a second share would arrive without its home line, and neither does a second
    // line, which holds a share only through the line it was admitted beside.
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
                    && !listing.IsSecondLine
                    && listing.Security.Isin == isin
                    && !codes.Contains(listing.MarketIdentifierCode),
                cancellationToken
            );
    }

    // Whether the store holds the company on another market: an active listing outside this market's venues of a security
    // with this ISIN, or of an issuer with the register's LEI. The row's own listing is on this market, so it never
    // counts and every later pass answers the same; the first market to admit an unheld company keeps it. A listing on a
    // market that allows requested lines elsewhere never counts either, and nor does a second line.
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
                    && !listing.IsSecondLine
                    && !codes.Contains(listing.MarketIdentifierCode)
                    && (
                        listing.Security.Isin == isin
                        || byLei && listing.Security.Issuer.LegalEntityIdentifier == lei
                    ),
                cancellationToken
            );
    }

    // Where GLEIF maps an ISIN to no issuer, registers can file it under different LEIs: the issuer a verified listing holds
    // the security under stands when another register names it, since one register alone never proves another company. A
    // second line proves nothing here: it joined the security without stating its issuer.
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
                && !listing.IsSecondLine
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
    // product page are the expensive calls, and a changed symbol, ISIN, venue or URL always re-verifies. A line whose
    // standing changed (a second line now home or requested) re-verifies too. A second line never writes its company's LEI
    // or names, so neither missing from the company makes it due again.
    private static async Task<bool> IsCurrent(
        IServiceProvider services,
        EquityMarket market,
        string sourceKey,
        EquityMarketDirectoryRow row,
        EquityMarketDirectoryAdmission admission,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var listings = services.GetRequiredService<EquityListingRepository>();
        var url = row.SourceUrl.AbsoluteUri;
        var secondLine = admission.SecondLineOf != null;
        var directoryName = secondLine ? null : row.Name?.Trim();
        var canResolveLei =
            !secondLine && InternationalSecurityIdentifiers.IsValidLei(admission.Firds.Lei);
        var verified = await listings
            .GetAll()
            .Where(listing =>
                listing.Active
                && listing.IsSecondLine == secondLine
                && listing.IdentityState == EquityIdentityState.Verified
                && listing.MarketIdentifierCode == row.MarketIdentifierCode
                && listing.Ticker == row.Symbol
                && listing.Security.Isin == row.Isin
                && (listing.SecondLineIsin == null || listing.SecondLineIsin == row.Isin)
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
        DisputedIssuerEvidence disputed = null,
        EquitySecondLineAnchor secondLineOf = null,
        FirdsIssuerResolution resolution = null
    )
    {
        var input = ReadInput(
            market,
            sourceKey,
            row,
            product,
            firds,
            issuer,
            firdsIssuer,
            firdsLines,
            exchangeTradedProduct,
            subFund,
            subFundUmbrella,
            receiptIssuer,
            registrar,
            requestedLine,
            disputed,
            secondLineOf,
            resolution,
            out var inactiveIssuer
        );
        if (inactiveIssuer)
            throw new InvalidDataException(InactiveIssuerMessage);
        return input;
    }

    internal const string InactiveIssuerMessage = "GLEIF issuer is not a current legal identity.";

    internal static EquityDirectoryListingInput ReadInput(
        EquityMarket market,
        string sourceKey,
        EquityMarketDirectoryRow row,
        EquityMarketDirectoryProduct product,
        FirdsInstrumentRecord firds,
        GleifIssuerIdentity issuer,
        GleifIssuerIdentity firdsIssuer,
        IReadOnlyCollection<FirdsInstrumentRecord> firdsLines,
        bool exchangeTradedProduct,
        GleifIssuerIdentity subFund,
        string subFundUmbrella,
        GleifIssuerIdentity receiptIssuer,
        ReceiptRegistrarEvidence registrar,
        bool requestedLine,
        DisputedIssuerEvidence disputed,
        EquitySecondLineAnchor secondLineOf,
        FirdsIssuerResolution resolution,
        out bool inactiveIssuer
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
        if (
            resolution != null
            && (
                exchangeTradedProduct
                || requestedLine
                || secondLineOf != null
                || !FirdsIssuerDisagreement.Applies(firds, issuer)
            )
        )
            throw new InvalidDataException(
                "Issuer disagreement can be decided only for a homed share."
            );
        var issuerLei =
            resolution?.Winner.LegalEntityIdentifier ?? disputed?.IssuerLine.Lei ?? firds.Lei;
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
        var confirmedIssuer =
            resolution?.Winner ?? subFund ?? receiptIssuer ?? firdsIssuer ?? issuer;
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
                        || secondLineOf != null
                        || !EquityMarketDirectoryGate.IsExchangeTradedProductLine(
                            market,
                            row,
                            firds
                        )
                : secondLineOf != null
                    ? requestedLine
                        || !EquityMarketDirectoryGate.IsHeldSecondLine(
                            market,
                            row,
                            firds,
                            [secondLineOf]
                        )
                : requestedLine
                    ? !EquityMarketDirectoryGate.IsRequestedLine(market, row, firds, firdsLines)
                : !EquityMarketDirectoryGate.IsHomeShare(market, row, firds, firdsLines)
            )
        )
            throw new InvalidDataException(
                "Directory identity sources disagree on the requested security."
            );
        var confirmedByBothSources =
            !exchangeTradedProduct
            && !requestedLine
            && secondLineOf == null
            && issuer.LegalEntityIdentifier != null
            && issuer.LegalEntityIdentifier == firds.Lei;
        inactiveIssuer =
            confirmedIssuer.LegalEntityIdentifier != null
            && (
                confirmedIssuer.EntityStatus != "ACTIVE"
                || confirmedIssuer.RegistrationStatus is not ("ISSUED" or "LAPSED")
            );
        if (
            confirmedIssuer.LegalEntityIdentifier != null
            && issuerLei != null
            && confirmedIssuer.LegalEntityIdentifier != issuerLei
        )
            throw new InvalidDataException(
                inactiveIssuer
                    ? InactiveIssuerMessage
                    : "FIRDS and GLEIF disagree on the security's issuer."
            );
        if (
            secondLineOf?.LegalEntityIdentifier != null
            && confirmedIssuer.LegalEntityIdentifier != null
            && secondLineOf.LegalEntityIdentifier != confirmedIssuer.LegalEntityIdentifier
        )
            throw new InvalidDataException(
                inactiveIssuer
                    ? InactiveIssuerMessage
                    : "GLEIF names another issuer than the company holding the security."
            );
        var token = product.ReportedCurrency ?? row.ReportedCurrency;
        var quoted = EquityQuotationUnits.TryResolve(token, out var currency, out var multiplier);
        return new EquityDirectoryListingInput
        {
            Source = sourceKey,
            // A source keyed on its register's LEI is keyed on the one that decided, so the disputed LEI keeps naming only
            // the issuer it already names for the source.
            SourceIssuerIdentifier =
                (disputed != null || resolution != null)
                && product.SourceIssuerIdentifier == firds.Lei
                    ? issuerLei
                    : product.SourceIssuerIdentifier,
            // The write refuses the row unless the security still resolves to the issuer the evidence names.
            ProvenIssuerId = disputed?.IssuerId,
            ProvenSecurityId = secondLineOf?.SecurityId,
            SecondLine = secondLineOf != null,
            SourceSecurityIdentifier = row.SourceSecurityIdentifier,
            SourceListingIdentifier = row.SourceListingIdentifier,
            TakeSuspendedRegisterTicker =
                resolution == null
                && sourceKey == EquityMarketCatalog.RegisterDirectorySource
                && row.TakeSuspendedRegisterTicker,
            IssuerName = confirmedIssuer.LegalName ?? product.Name ?? row.Name,
            IssuerNameAliases = new[] { row.Name, product.Name }
                .Concat(product.NameAliases)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToList(),
            LegalEntityIdentifier = confirmedIssuer.LegalEntityIdentifier,
            ProvisionalIssuer = resolution != null,
            ConfirmedIssuerByBothSources = confirmedByBothSources,
            // A fund issuer's GLEIF ISINs are its sibling funds (an umbrella lists every sub-fund), and a registrar's
            // are other companies' receipts, never this line's own securities, so such a line claims only its ISIN.
            RelatedIsins =
                firdsIssuer == null
                && subFund == null
                && receiptIssuer == null
                && resolution == null
                && !exchangeTradedProduct
                    ? issuer.RelatedIsins
                    : [row.Isin],
            Isin = row.Isin,
            Ticker = row.Symbol,
            MarketIdentifierCode = row.MarketIdentifierCode,
            MarketCountryCode = market.CountryCode,
            // A row the home rule admitted may take its company's presentation from a line of its share in another
            // country, such as a requested line admitted before this home market joined the catalog.
            HomeListing = !exchangeTradedProduct && !requestedLine && secondLineOf == null,
            ListedOn =
                sourceKey == EquityMarketCatalog.RegisterDirectorySource
                && firds.FirstTradeDate is { } first
                    ? DateOnly.FromDateTime(first)
                    : null,
            ExtendedSessionMarketIdentifierCodes = [.. EquityMarketCatalog.ExtendedSessionCodes],
            MarketCurrencies = new(EquityMarketCatalog.MarketCurrencies, StringComparer.Ordinal),
            TradingCurrency = quoted ? currency : null,
            QuoteUnitMultiplier = quoted ? multiplier : null,
            SecurityType =
                exchangeTradedProduct ? EquityMarketDirectoryGate.ProductKind(row, firds.Cfi)
                : secondLineOf != null ? null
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
                    IssuerDisagreement = resolution == null
                        ? null
                        : new
                        {
                            Lei = resolution.Winner.LegalEntityIdentifier,
                            resolution.Reason,
                            resolution.OtherIsin,
                            resolution.RegisterIssuer,
                            resolution.Corroboration,
                            resolution.RepeatedDisagreement,
                            FirdsIssuerDisagreement.MappingVersion,
                        },
                    SubFund = subFund,
                    SubFundUmbrella = subFundUmbrella,
                    ReceiptIssuer = receiptIssuer,
                    SecondLineOf = secondLineOf,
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
