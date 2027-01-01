using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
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
    /// Checks every security stamped as common shares from that title. Its kind stays only while the title selected for
    /// the line it came from (<see cref="UsLineTitle.LoadForSecurities"/>) names common shares, so the stored kind never
    /// says more than a reader of that line is told. Returns how many lost it.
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
            if (
                StoredRegistrationTitle.Classify(titles.GetValueOrDefault(security.Id))
                == ListedSecurityType.CommonShares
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
}
