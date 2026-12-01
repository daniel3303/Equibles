using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories;

public class EquityListingRepository : BaseRepository<EquityListing>
{
    public EquityListingRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>The recorded first dates each symbol names its listing, per <see cref="EquityListingSymbolStart"/>.</summary>
    public IQueryable<EquityListingSymbolStart> GetSymbolStarts() =>
        DbContext.Set<EquityListingSymbolStart>().AsQueryable();

    // A cadence stamp, not identity: one row-scoped update that re-checks the listing still carries the
    // ticker on the venue it was fetched for, so no identity lock is taken and a stale target stamps nothing.
    public async Task<bool> StampPriceSyncAttempt(
        Guid listingId,
        string marketIdentifierCode,
        string ticker,
        DateTime attemptedAt,
        CancellationToken cancellationToken = default
    )
    {
        var current = GetAll()
            .Where(listing =>
                listing.Id == listingId
                && listing.Active
                && listing.IdentityState == EquityIdentityState.Verified
                && listing.MarketIdentifierCode == marketIdentifierCode
                && listing.Ticker == ticker
            );
        if (DbContext.Database.IsRelational())
            return await current.ExecuteUpdateAsync(
                    setters =>
                        setters.SetProperty(
                            listing => listing.YahooPriceSyncAttemptedAt,
                            attemptedAt
                        ),
                    cancellationToken
                ) == 1;
        var listing = await current.SingleOrDefaultAsync(cancellationToken);
        if (listing == null)
            return false;
        listing.YahooPriceSyncAttemptedAt = attemptedAt;
        await DbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Stamps a US listing whose symbol the price provider does not know, so the crawl can space
    /// its next ask. US listings carry no venue identity state, so the symbol itself is revalidated.
    /// A symbol SEC's directory first listed on or after <paramref name="newSymbolSince"/> is never
    /// stamped: the provider picks a new listing or a changed ticker up within days. Neither is the
    /// listing of an issuer admitted on a final prospectus filed since then, which the directory
    /// still shows without an exchange.
    /// </summary>
    public async Task<bool> StampUsPriceSyncAttempt(
        Guid listingId,
        string ticker,
        DateTime attemptedAt,
        DateOnly newSymbolSince,
        CancellationToken cancellationToken = default
    )
    {
        var observations = DbContext.Set<SecTickerDirectoryObservation>();
        var admissions = DbContext.Set<SecListingEvidenceCheck>();
        // The directory ledger stores the identity form, without the class separator a listing keeps.
        var directoryTicker = TickerNormalizer.NormalizeIdentity(ticker);
        var current = GetAll()
            .Where(listing =>
                listing.Id == listingId
                && listing.Active
                && listing.MarketCountryCode == "US"
                && listing.Ticker == ticker
                && !observations.Any(observation =>
                    observation.Cik == listing.Security.Issuer.Cik
                    && observation.Ticker == directoryTicker
                    && observation.FirstObservedOn >= newSymbolSince
                )
                && !admissions.Any(check =>
                    check.Cik == listing.Security.Issuer.Cik
                    && check.Outcome == SecListingEvidenceOutcome.Admitted
                    && check.ProspectusFiledOn >= newSymbolSince
                )
            );
        if (DbContext.Database.IsRelational())
            return await current.ExecuteUpdateAsync(
                    setters =>
                        setters.SetProperty(
                            listing => listing.YahooPriceSyncAttemptedAt,
                            attemptedAt
                        ),
                    cancellationToken
                ) == 1;
        var listing = await current.SingleOrDefaultAsync(cancellationToken);
        if (listing == null)
            return false;
        listing.YahooPriceSyncAttemptedAt = attemptedAt;
        await DbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    // The caller supplies source-validated USD evidence; the database revalidates exact
    // current U.S. ownership under the same lock used by directory writers.
    public async Task<bool> RecordUsDollarQuotation(
        Guid issuerId,
        string ticker,
        string source,
        string payloadJson,
        CancellationToken cancellationToken = default,
        Guid? expectedListingId = null
    )
    {
        if (DbContext.Database.CurrentTransaction != null)
            throw new InvalidOperationException(
                "Quotation capture requires an independent transaction."
            );
        await using var transaction = await DbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        await DbContext.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(1163282519, 7457)",
            cancellationToken
        );
        var candidates = await GetUsByTicker(ticker)
            .AsNoTracking()
            .Select(row => new
            {
                row.Id,
                row.Security.EquityIssuerId,
                row.TradingCurrency,
                row.QuoteUnitMultiplier,
            })
            .Take(2)
            .ToListAsync(cancellationToken);
        if (
            candidates.Count != 1
            || candidates[0].EquityIssuerId != issuerId
            || expectedListingId.HasValue && candidates[0].Id != expectedListingId.Value
        )
            return false;
        var listing = candidates[0];
        if (
            listing.TradingCurrency is not (null or "USD")
            || listing.QuoteUnitMultiplier is not (null or 1m)
        )
            return false;
        await EquityDirectorySourceRecordRepository.Append(
            DbContext,
            source,
            listing.Id.ToString(),
            payloadJson,
            cancellationToken
        );
        var updated = await GetUsByTicker(ticker)
            .Where(row =>
                row.Id == listing.Id
                && row.Security.EquityIssuerId == issuerId
                && (row.TradingCurrency == null || row.TradingCurrency == "USD")
                && (row.QuoteUnitMultiplier == null || row.QuoteUnitMultiplier == 1m)
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(row => row.TradingCurrency, "USD")
                        .SetProperty(row => row.QuoteUnitMultiplier, 1m),
                cancellationToken
            );
        if (updated != 1)
            return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // A provider observation corroborates an already-verified venue identity; it cannot
    // promote an unknown listing, change denomination, or move a retained instrument.
    public async Task<bool> RecordVerifiedQuotation(
        EquityListingQuotationEvidence evidence,
        CancellationToken cancellationToken = default
    )
    {
        if (DbContext.Database.CurrentTransaction != null)
            throw new InvalidOperationException(
                "Quotation capture requires an independent transaction."
            );
        await using var transaction = await DbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        await DbContext.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(1163282519, 7457)",
            cancellationToken
        );
        var matches = await GetAll()
            .ForVerifiedSource(evidence.Binding)
            .AnyAsync(cancellationToken);
        if (!matches)
            return false;
        await EquityDirectorySourceRecordRepository.Append(
            DbContext,
            evidence.Source,
            evidence.Binding.EquityListingId.ToString(),
            evidence.PayloadJson,
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public IQueryable<EquityListing> GetByRecordedUsSymbol(Guid issuerId, string ticker) =>
        GetAll()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && listing.Security.EquityIssuerId == issuerId
                && (
                    listing.Ticker == ticker
                    || listing.TickerAliases.Any(alias => alias.Ticker == ticker)
                )
            );

    public IQueryable<EquityListingSymbolReference> GetRecordedUsSymbols(
        IEnumerable<Guid> issuerIds
    )
    {
        var listings = GetAll()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            );
        return listings
            .Select(listing => new EquityListingSymbolReference
            {
                EquityIssuerId = listing.Security.EquityIssuerId,
                EquityListingId = listing.Id,
                Ticker = listing.Ticker,
            })
            .Union(
                listings
                    .SelectMany(listing => listing.TickerAliases)
                    .Select(alias => new EquityListingSymbolReference
                    {
                        EquityIssuerId = alias.Listing.Security.EquityIssuerId,
                        EquityListingId = alias.EquityListingId,
                        Ticker = alias.Ticker,
                    })
            );
    }

    public IQueryable<EquityListing> GetVerifiedByMarket(string mic, string ticker) =>
        GetAll()
            .Where(row =>
                row.Active
                && row.IdentityState == EquityIdentityState.Verified
                && row.MarketIdentifierCode == mic
                && row.Ticker == ticker
            );

    public IQueryable<EquityListing> GetActiveUsListings() =>
        GetAll().Where(listing => listing.Active && listing.MarketCountryCode == "US");

    public IQueryable<EquityListing> GetUsByTicker(string ticker) =>
        GetActiveUsListings().Where(listing => listing.Ticker == ticker);

    /// <summary>
    /// Moves listings onto another security of their issuer, inside the caller's transaction. The
    /// corporate-action identity trigger refuses to move a listing that records a dividend or a split, so
    /// those rows are lifted out first and go back unchanged: the issuer, ticker and currency their
    /// insert checks read stay the same.
    /// </summary>
    public async Task MoveToSecurity(
        IReadOnlyCollection<Guid> listingIds,
        Guid securityId,
        CancellationToken cancellationToken
    )
    {
        var ids = listingIds.ToArray();
        if (!DbContext.Database.IsRelational())
        {
            foreach (
                var listing in await GetAll()
                    .Where(row => ids.Contains(row.Id))
                    .ToListAsync(cancellationToken)
            )
                listing.EquitySecurityId = securityId;
            await DbContext.SaveChangesAsync(cancellationToken);
            return;
        }
        if (DbContext.Database.CurrentTransaction == null)
            throw new InvalidOperationException(
                "Moving listings requires the caller's transaction."
            );
        foreach (var statement in LiftStatements)
        {
            await DbContext.Database.ExecuteSqlRawAsync(statement, [ids], cancellationToken);
        }
        await DbContext.Database.ExecuteSqlRawAsync(
            "UPDATE \"EquityListing\" SET \"EquitySecurityId\" = {0} WHERE \"Id\" = ANY({1})",
            [securityId, ids],
            cancellationToken
        );
        foreach (var statement in RestoreStatements)
        {
            await DbContext.Database.ExecuteSqlRawAsync(statement, cancellationToken);
        }
    }

    // The listing-bound corporate actions the identity trigger guards. Each table's rows leave and are staged in one
    // statement, so a write committed in between cannot be overwritten by an older copy; the staging tables are dropped
    // once restored, so a second move in the same transaction stages again.
    private static readonly string[] LiftStatements =
    [
        "CREATE TEMP TABLE moved_cash_dividend ON COMMIT DROP AS SELECT * FROM \"CashDividend\" WITH NO DATA",
        "WITH lifted AS (DELETE FROM \"CashDividend\" WHERE \"EquityListingId\" = ANY({0}) RETURNING *) INSERT INTO moved_cash_dividend SELECT * FROM lifted",
        "CREATE TEMP TABLE moved_stock_split ON COMMIT DROP AS SELECT * FROM \"StockSplit\" WITH NO DATA",
        "WITH lifted AS (DELETE FROM \"StockSplit\" WHERE \"EquityListingId\" = ANY({0}) RETURNING *) INSERT INTO moved_stock_split SELECT * FROM lifted",
    ];

    private static readonly string[] RestoreStatements =
    [
        "INSERT INTO \"CashDividend\" SELECT * FROM moved_cash_dividend",
        "DROP TABLE moved_cash_dividend",
        "INSERT INTO \"StockSplit\" SELECT * FROM moved_stock_split",
        "DROP TABLE moved_stock_split",
    ];
}
