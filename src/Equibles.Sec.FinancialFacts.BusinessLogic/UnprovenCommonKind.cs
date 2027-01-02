using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Takes back the kind of a security whose line is titled just "Common" while nothing proves that to be the whole title.
/// Readers go by the stored kind alone, so a kind that outlived its proof would keep a "Common Units" cut to its first
/// word among the common shares.
/// </summary>
public static class UnprovenCommonKind
{
    /// <summary>
    /// Checks every security whose stored title, or a row of its issuer, is that one word, against the title selected for
    /// the line it is titled by (<see cref="UsLineTitle.LoadForSecurities"/>), so the stored kind never says more than a
    /// reader of that line is told. A kind from a whole title goes too while the newer row under the line's symbol is an
    /// unproven "Common": the line can keep its symbol when its shares are reclassified. Returns how many lost it.
    /// </summary>
    public static async Task<int> TakeBack(
        DbContext dbContext,
        CancellationToken cancellationToken
    ) =>
        await TakeBack(
            dbContext,
            await Stamped(dbContext).ToListAsync(cancellationToken),
            beforeStamp: false,
            cancellationToken
        );

    /// <summary>
    /// The same for one issuer in the write that took the registrations of <paramref name="symbols"/> or their proof
    /// away. Every symbol a security has or had brings it up for the check.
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
        if (stamped.Count == 0)
            return;
        var touched = symbols.Select(TickerNormalizer.NormalizeIdentity).ToHashSet();
        var holders = (await UsSecuritySymbol.Load(dbContext, [issuerId], cancellationToken))
            .Where(held => touched.Contains(held.Symbol))
            .Select(held => held.SecurityId)
            .ToHashSet();
        await TakeBack(
            dbContext,
            stamped.Where(security => holders.Contains(security.Id)).ToList(),
            beforeStamp: true,
            cancellationToken
        );
    }

    private static async Task<int> TakeBack(
        DbContext dbContext,
        List<EquitySecurity> stamped,
        bool beforeStamp,
        CancellationToken cancellationToken
    )
    {
        var titles = await UsLineTitle.LoadForSecurities(
            dbContext,
            stamped.Select(security => security.EquityIssuerId).Distinct().ToList(),
            beforeStamp,
            cancellationToken
        );
        var takenBack = 0;
        foreach (var security in stamped)
        {
            var line = titles.GetValueOrDefault(security.Id);
            var keepsItsKind = BareCommonTitle.Is(security.RegistrationTitle)
                ? StoredRegistrationTitle.Classify(line) == ListedSecurityType.CommonShares
                : line?.IsUnprovenCommon != true;
            if (keepsItsKind)
                continue;
            // Conditioned on the values just read, so a filing extracted meanwhile keeps its own stamp.
            takenBack += await dbContext
                .Set<EquitySecurity>()
                .Where(row =>
                    row.Id == security.Id
                    && row.RegistrationTitle == security.RegistrationTitle
                    && row.RegistrationType == security.RegistrationType
                )
                .ExecuteUpdateAsync(
                    update =>
                        update.SetProperty(row => row.RegistrationType, ListedSecurityType.Other),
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
                security.RegistrationTitle != null
                && security.RegistrationType != ListedSecurityType.Other
                && (
                    security.RegistrationTitle.Trim().ToLower() == "common"
                        ? security.RegistrationType == ListedSecurityType.CommonShares
                        : dbContext
                            .Set<IssuerSecurityRegistration>()
                            .Any(row =>
                                row.EquityIssuerId == security.EquityIssuerId
                                && row.Title.Trim().ToLower() == "common"
                            )
                )
            );
}
