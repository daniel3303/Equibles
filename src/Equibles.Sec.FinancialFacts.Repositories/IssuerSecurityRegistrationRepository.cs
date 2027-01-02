using Equibles.CommonStocks.Data.Helpers;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class IssuerSecurityRegistrationRepository : BaseRepository<IssuerSecurityRegistration>
{
    public IssuerSecurityRegistrationRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<IssuerSecurityRegistration> GetByIssuerId(Guid issuerId)
    {
        return GetAll().Where(s => s.EquityIssuerId == issuerId);
    }

    /// <summary>
    /// The rows titled just "Common" whose filing was read in full (<see cref="BareCommonTitle"/>), as rows: whether
    /// another security of the issuer has or had the row's symbol is not checked, so a row here does not yet prove a
    /// security's title. A reader that classifies a line takes <see cref="GetLineTitles"/> instead.
    /// </summary>
    public IQueryable<IssuerSecurityRegistration> GetCommonTitlesReadInFull() =>
        BareCommonTitle.ReadInFull(GetAll(), DbContext);

    /// <summary>
    /// The ids of the rows of <see cref="GetCommonTitlesReadInFull"/> under a symbol no two US securities of the issuer
    /// have or had. For a reader of rows whose symbol may be on no listing at all.
    /// </summary>
    public async Task<HashSet<Guid>> GetUnsharedCommonTitles(CancellationToken cancellationToken)
    {
        var rows = await GetCommonTitlesReadInFull()
            .Select(row => new
            {
                row.Id,
                row.EquityIssuerId,
                row.TradingSymbol,
            })
            .ToListAsync(cancellationToken);
        var shared = UsSecuritySymbol.Shared(
            await UsSecuritySymbol.Load(
                DbContext,
                rows.Select(row => row.EquityIssuerId).Distinct().ToList(),
                cancellationToken
            )
        );
        return rows.Where(row =>
                !shared.Contains(
                    (row.EquityIssuerId, TickerNormalizer.NormalizeIdentity(row.TradingSymbol))
                )
            )
            .Select(row => row.Id)
            .ToHashSet();
    }

    /// <summary>
    /// The title to classify each US listing of these issuers by and whether it is proven, by listing id. Pass both to
    /// <c>StoredRegistrationTitle.Classify</c>.
    /// </summary>
    public Task<Dictionary<Guid, UsLineTitle>> GetLineTitles(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    ) => UsLineTitle.Load(DbContext, issuerIds, cancellationToken);

    /// <summary>
    /// Whether more than one US security of the issuer has or had this symbol, so that a bare "Common" filed under it
    /// proves none of them (<see cref="UsSecuritySymbol.Shared"/>).
    /// </summary>
    public async Task<bool> IsSharedSymbol(
        Guid issuerId,
        string symbol,
        CancellationToken cancellationToken
    ) =>
        UsSecuritySymbol
            .Shared(await UsSecuritySymbol.Load(DbContext, [issuerId], cancellationToken))
            .Contains((issuerId, TickerNormalizer.NormalizeIdentity(symbol)));
}
