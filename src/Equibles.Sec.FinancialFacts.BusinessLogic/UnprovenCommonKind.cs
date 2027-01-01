using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Takes back the kind a security got from a registered title of just "Common" once nothing proves that title any more.
/// Readers go by the stored kind alone, so a kind that outlived its proof would keep a "Common Units" cut to its first
/// word among the common shares.
/// </summary>
public static class UnprovenCommonKind
{
    /// <summary>
    /// Checks every security stamped as common shares from that title: its kind stays while a registration under one of
    /// its US symbols proves the title (<see cref="BareCommonTitle.ReadInFull"/>) or names common shares in full.
    /// Returns how many lost it.
    /// </summary>
    public static async Task<int> TakeBack(DbContext dbContext, CancellationToken cancellationToken)
    {
        var stamped = await Stamped(dbContext).ToListAsync(cancellationToken);
        if (stamped.Count == 0)
            return 0;
        var issuerIds = stamped.Select(security => security.EquityIssuerId).Distinct().ToList();
        var proven = await BareCommonTitle
            .ReadInFull(Registrations(dbContext, issuerIds), dbContext)
            .Select(row => row.Id)
            .ToHashSetAsync(cancellationToken);
        return await TakeBack(
            dbContext,
            stamped,
            row => proven.Contains(row.Id),
            symbols: null,
            cancellationToken
        );
    }

    /// <summary>
    /// The same for one issuer in the write that took the registrations of <paramref name="symbols"/> or their proof
    /// away. The filing being read is stamped only afterwards, so a proof recorded on another row counts here as it is.
    /// </summary>
    public static async Task TakeBack(
        DbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<string> symbols,
        CancellationToken cancellationToken
    )
    {
        if (symbols.Count == 0)
            return;
        var stamped = await Stamped(dbContext)
            .Where(security => security.EquityIssuerId == issuerId)
            .ToListAsync(cancellationToken);
        if (stamped.Count > 0)
            await TakeBack(
                dbContext,
                stamped,
                row => row.FullTitleDocumentId != null && row.FullTitleXbrlContentId != null,
                symbols.Select(TickerNormalizer.NormalizeIdentity).ToHashSet(),
                cancellationToken
            );
    }

    private static async Task<int> TakeBack(
        DbContext dbContext,
        List<EquitySecurity> stamped,
        Func<IssuerSecurityRegistration, bool> isProven,
        HashSet<string> symbols,
        CancellationToken cancellationToken
    )
    {
        var securityIds = stamped.Select(security => security.Id).ToList();
        var issuerIds = stamped.Select(security => security.EquityIssuerId).Distinct().ToList();
        var symbolsBySecurity = (
            await dbContext
                .Set<EquityListing>()
                .AsNoTracking()
                .Where(listing =>
                    listing.MarketCountryCode == "US"
                    && securityIds.Contains(listing.EquitySecurityId)
                )
                .Select(listing => new { listing.EquitySecurityId, listing.Ticker })
                .ToListAsync(cancellationToken)
        ).ToLookup(
            listing => listing.EquitySecurityId,
            listing => TickerNormalizer.NormalizeIdentity(listing.Ticker)
        );
        var namedAsCommon = (
            await Registrations(dbContext, issuerIds).ToListAsync(cancellationToken)
        )
            .Where(row =>
                StoredRegistrationTitle.Classify(row.Title, isProven(row))
                == ListedSecurityType.CommonShares
            )
            .Select(row =>
                (row.EquityIssuerId, Symbol: TickerNormalizer.NormalizeIdentity(row.TradingSymbol))
            )
            .ToHashSet();

        var takenBack = 0;
        foreach (var security in stamped)
        {
            var own = symbolsBySecurity[security.Id].Where(symbol => symbol != null).ToList();
            if (
                symbols != null && !own.Any(symbols.Contains)
                || own.Any(symbol => namedAsCommon.Contains((security.EquityIssuerId, symbol)))
            )
                continue;
            var unproven = StoredRegistrationTitle.Classify(
                security.RegistrationTitle,
                isReadInFull: false
            );
            // Conditioned on the values just read, so a filing extracted meanwhile keeps its own stamp.
            takenBack += await dbContext
                .Set<EquitySecurity>()
                .Where(row =>
                    row.Id == security.Id
                    && row.RegistrationTitle == security.RegistrationTitle
                    && row.RegistrationType == security.RegistrationType
                )
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.RegistrationType, unproven),
                    cancellationToken
                );
        }
        return takenBack;
    }

    // BareCommonTitle.Is, spelled out for EF.
    private static IQueryable<EquitySecurity> Stamped(DbContext dbContext) =>
        dbContext
            .Set<EquitySecurity>()
            .AsNoTracking()
            .Where(security =>
                security.RegistrationType == ListedSecurityType.CommonShares
                && security.RegistrationTitle != null
                && security.RegistrationTitle.Trim().ToLower() == "common"
            );

    private static IQueryable<IssuerSecurityRegistration> Registrations(
        DbContext dbContext,
        List<Guid> issuerIds
    ) =>
        dbContext
            .Set<IssuerSecurityRegistration>()
            .AsNoTracking()
            .Where(row => issuerIds.Contains(row.EquityIssuerId));
}
