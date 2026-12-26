using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Re-applies <see cref="ListedSecurityClassifier"/> to every stored <see cref="EquitySecurity.RegistrationTitle"/>.
/// The type is otherwise written only when a new filing is extracted, so a classifier change would
/// never reach an issuer that stopped filing; this pass makes every change reach the stored rows.
/// </summary>
public static class RegistrationTypeRestamp
{
    public static async Task<int> Apply(
        DbContext dbContext,
        CancellationToken cancellationToken = default
    )
    {
        var securities = dbContext.Set<EquitySecurity>();
        var stored = await securities
            .AsNoTracking()
            .Where(security => security.RegistrationTitle != null)
            .Select(security => new
            {
                security.Id,
                security.RegistrationTitle,
                security.RegistrationType,
            })
            .ToListAsync(cancellationToken);
        var titledCommonInFull = stored.Any(row => BareCommonTitle.Is(row.RegistrationTitle))
            ? await SecuritiesTitledCommonInFull(dbContext, cancellationToken)
            : [];

        var restamped = 0;
        foreach (var row in stored)
        {
            var classified = ListedSecurityClassifier.Classify(row.RegistrationTitle);
            if (classified == row.RegistrationType)
                continue;
            // Without proof the security keeps the kind it has.
            if (BareCommonTitle.Is(row.RegistrationTitle) && !titledCommonInFull.Contains(row.Id))
                continue;
            // Conditioned on the values just read, so a filing extracted meanwhile keeps its own stamp.
            restamped += await securities
                .Where(security =>
                    security.Id == row.Id
                    && security.RegistrationTitle == row.RegistrationTitle
                    && security.RegistrationType == row.RegistrationType
                )
                .ExecuteUpdateAsync(
                    update => update.SetProperty(security => security.RegistrationType, classified),
                    cancellationToken
                );
        }
        return restamped;
    }

    // A security keeps the title of whichever filing stamped it, and that filing's row may since have been
    // corrected, withdrawn or superseded under another symbol. So the proof is a fully read row for the symbol
    // the security's own US line carries now: another security of the issuer never lends its row, and a symbol
    // two of the issuer's securities have carried proves neither.
    private static async Task<HashSet<Guid>> SecuritiesTitledCommonInFull(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var rows = (
            await BareCommonTitle
                .ReadInFull(
                    dbContext.Set<IssuerSecurityRegistration>().AsNoTracking(),
                    dbContext.Set<Document>()
                )
                .Select(row => new { row.EquityIssuerId, row.TradingSymbol })
                .ToListAsync(cancellationToken)
        )
            .Select(row =>
                (row.EquityIssuerId, Symbol: TickerNormalizer.NormalizeIdentity(row.TradingSymbol))
            )
            .Where(row => row.Symbol != null)
            .ToHashSet();
        if (rows.Count == 0)
            return [];

        var issuerIds = rows.Select(row => row.EquityIssuerId).Distinct().ToList();
        var lines = await dbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new
            {
                listing.Security.EquityIssuerId,
                listing.EquitySecurityId,
                listing.Ticker,
            })
            .ToListAsync(cancellationToken);
        return lines
            .GroupBy(
                line =>
                    (line.EquityIssuerId, Symbol: TickerNormalizer.NormalizeIdentity(line.Ticker)),
                line => line.EquitySecurityId
            )
            .Where(line => rows.Contains(line.Key))
            .Select(line => line.Distinct().ToList())
            .Where(carriers => carriers.Count == 1)
            .Select(carriers => carriers[0])
            .ToHashSet();
    }
}
