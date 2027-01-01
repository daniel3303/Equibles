using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Re-applies <see cref="ListedSecurityClassifier"/> to every stored <see cref="EquitySecurity.RegistrationTitle"/>.
/// The type is otherwise written only when a new filing is extracted, so a classifier change would
/// never reach an issuer that stopped filing; this pass makes every change reach the stored rows. A kind that came from
/// a "Common" nothing proves any more is taken back (<see cref="UnprovenCommonKind"/>).
/// </summary>
public static class RegistrationTypeRestamp
{
    public static async Task<int> Apply(
        DbContext dbContext,
        CancellationToken cancellationToken = default
    )
    {
        var restamped = await UnprovenCommonKind.TakeBack(dbContext, cancellationToken);
        var securities = dbContext.Set<EquitySecurity>();
        var stored = await securities
            .AsNoTracking()
            .Where(security => security.RegistrationTitle != null)
            .Select(security => new
            {
                security.Id,
                security.EquityIssuerId,
                security.RegistrationTitle,
                security.RegistrationType,
            })
            .ToListAsync(cancellationToken);
        var titles = await UsLineTitle.LoadForSecurities(
            dbContext,
            stored
                .Where(row => BareCommonTitle.Is(row.RegistrationTitle))
                .Select(row => row.EquityIssuerId)
                .Distinct()
                .ToList(),
            beforeStamp: false,
            cancellationToken
        );

        foreach (var row in stored)
        {
            var classified = ListedSecurityClassifier.Classify(row.RegistrationTitle);
            if (classified == row.RegistrationType)
                continue;
            // Without proof the title names no kind, so what the security still has rests on something else. The line it
            // came from decides, as it does for a reader and for a kind taken back.
            if (
                BareCommonTitle.Is(row.RegistrationTitle)
                && StoredRegistrationTitle.Classify(titles.GetValueOrDefault(row.Id)) != classified
            )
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
}
