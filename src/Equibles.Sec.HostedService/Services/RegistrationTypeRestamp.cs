using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Models;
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
        // BareCommonTitle.Is, spelled out for EF.
        var commonRowIssuers = await dbContext
            .Set<IssuerSecurityRegistration>()
            .Where(row => row.Title.Trim().ToLower() == "common")
            .Select(row => row.EquityIssuerId)
            .ToHashSetAsync(cancellationToken);
        var titles = await UsLineTitle.LoadForSecurities(
            dbContext,
            stored
                .Where(row =>
                    BareCommonTitle.Is(row.RegistrationTitle)
                    || commonRowIssuers.Contains(row.EquityIssuerId)
                )
                .Select(row => row.EquityIssuerId)
                .Distinct()
                .ToList(),
            beforeStamp: false,
            cancellationToken
        );

        foreach (var row in stored)
        {
            var line = titles.GetValueOrDefault(row.Id);
            var isBare = BareCommonTitle.Is(row.RegistrationTitle);
            // A newer "Common" under the line's symbol decides over a whole title stored before it.
            var classified =
                !isBare && BareCommonTitle.Is(line?.Title)
                    ? StoredRegistrationTitle.Classify(line)
                    : ListedSecurityClassifier.Classify(row.RegistrationTitle);
            if (classified == row.RegistrationType)
                continue;
            // Without proof the title names no kind, so what the security still has rests on something else. The line it
            // came from decides, as it does for a reader and for a kind taken back.
            if (isBare && StoredRegistrationTitle.Classify(line) != classified)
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
