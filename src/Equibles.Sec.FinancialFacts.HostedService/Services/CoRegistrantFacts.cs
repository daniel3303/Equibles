using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// The stored side of <see cref="RegistrantOwnership"/> for the filing reader: which registrant of a filing its
/// issuer is, what follows from that for the issuer, and the removal of rows that are another registrant's.
/// </summary>
internal sealed class CoRegistrantFacts(IServiceScopeFactory scopeFactory)
{
    private const int DeleteBatchSize = 5000;

    /// <summary>
    /// The issuer's role in the filing; null when the cover does not settle it and no other issuer stores the filing,
    /// so there is nobody its facts could belong to instead.
    /// </summary>
    internal async Task<RegistrantClaim> Resolve(
        Document document,
        FilingRegistrants registrants,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var shared = await new DocumentRepository(db)
            .GetLiveDocuments()
            .AnyAsync(
                other =>
                    other.AccessionNumber == document.AccessionNumber
                    && other.EquityIssuerId != document.EquityIssuerId,
                cancellationToken
            );
        var issuer = document.Issuer;
        var claim = RegistrantOwnership.Resolve(
            registrants,
            [issuer.Cik, .. issuer.SecondaryCiks],
            issuer.PeriodicReportFileNumber,
            shared
        );
        return claim.Role == FilingRegistrantRole.Unresolved && !shared ? null : claim;
    }

    /// <summary>
    /// Applies a role just recorded: whether the issuer's newest report is another company's, and, for the filer of a
    /// shared filing, a Company Facts replay when the import's watermark passed the filing while its cover was unread.
    /// </summary>
    internal async Task Record(
        Document document,
        RegistrantClaim claim,
        CancellationToken cancellationToken
    )
    {
        var isCoRegistrant = claim.Role == FilingRegistrantRole.CoRegistrant;
        var clearsStatus =
            claim.Role == FilingRegistrantRole.Filer && document.Issuer.FilesAsCoRegistrant == true;
        var mayHaveWaited =
            claim is { Role: FilingRegistrantRole.Filer, SharedWithAnotherIssuer: true }
            && document.XbrlFactsVersion < XbrlFactExtractionService.RegistrantReplayVersion;
        if (!isCoRegistrant && !clearsStatus && !mayHaveWaited)
            return;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        if (isCoRegistrant || clearsStatus)
        {
            var newest = await db.Set<IssuerCoverStatement>()
                .Where(row => row.EquityIssuerId == document.EquityIssuerId)
                .OrderByDescending(row => row.FiledDate)
                .ThenByDescending(row => row.AccessionNumber)
                .Select(row => row.RegistrantRole)
                .FirstAsync(cancellationToken);
            if (newest is FilingRegistrantRole.Filer or FilingRegistrantRole.CoRegistrant)
            {
                bool? files = newest == FilingRegistrantRole.CoRegistrant;
                await db.Set<EquityIssuer>()
                    .Where(row =>
                        row.Id == document.EquityIssuerId && row.FilesAsCoRegistrant != files
                    )
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(row => row.FilesAsCoRegistrant, files),
                        cancellationToken
                    );
            }
        }
        if (mayHaveWaited)
            await db.Set<FinancialFactsSyncStatus>()
                .Where(row =>
                    row.EquityIssuerId == document.EquityIssuerId
                    && row.LastFiledDateSeen >= document.ReportingDate
                    && !db.Set<FinancialFact>()
                        .Any(fact =>
                            fact.DocumentId == document.Id
                            && fact.DimensionsKey == ""
                            && fact.Source == FinancialFactSource.CompanyFacts
                        )
                )
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.ImporterVersion, 0),
                    cancellationToken
                );
    }

    /// <summary>
    /// Deletes what is stored for a co-registrant under the filing and is not one of <paramref name="own"/>: the
    /// other companies' figures, from Company Facts and from earlier reads alike, with the refusals that could restore
    /// them. A row already holding its own figure stays, at the value <see cref="FiledShareGate"/> corrected it to as
    /// well, so a second read changes nothing.
    /// </summary>
    internal async Task RemoveOthers(
        Document document,
        IReadOnlyCollection<FinancialFact> own,
        CancellationToken cancellationToken
    )
    {
        var kept = own.ToDictionary(FactKey.Of, fact => fact.Value);
        bool IsOwn(FinancialFact row) =>
            row.Source == FinancialFactSource.FilingXbrl
            && kept.TryGetValue(FactKey.Of(row), out var value)
            && value == row.Value;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        // The refusal ledger also holds other lanes' figures, which this cleanup does not own.
        var refusals = await db.Set<FinancialFactRefusal>()
            .Where(row =>
                row.EquityIssuerId == document.EquityIssuerId
                && row.AccessionNumber == document.AccessionNumber
                && BalanceSheetRefusalGate.JudgedSources.Contains(row.Source)
            )
            .ToListAsync(cancellationToken);
        var corrected = refusals
            .Where(row => IsOwn(row.ToFact()))
            .Select(row =>
                (Key: FactKey.Of(row.ToFact()), Value: FiledShareGate.CorrectedValue(row))
            )
            .Where(row => row.Value != null)
            .ToHashSet();
        bool IsOwnCorrected(FinancialFact row) =>
            row.Source == FinancialFactSource.FilingXbrl
            && corrected.Contains((FactKey.Of(row), row.Value));

        var stored = await db.Set<FinancialFact>()
            .AsNoTracking()
            .Where(row =>
                row.EquityIssuerId == document.EquityIssuerId
                && row.AccessionNumber == document.AccessionNumber
                && BalanceSheetRefusalGate.JudgedSources.Contains(row.Source)
            )
            .ToListAsync(cancellationToken);
        foreach (
            var ids in stored
                .Where(row => !IsOwn(row) && !IsOwnCorrected(row))
                .Select(row => row.Id)
                .Chunk(DeleteBatchSize)
        )
            await db.Set<FinancialFact>()
                .Where(row => ids.Contains(row.Id))
                .ExecuteDeleteAsync(cancellationToken);

        db.RemoveRange(refusals.Where(row => !IsOwn(row.ToFact())));
        await db.SaveChangesAsync(cancellationToken);
    }
}
