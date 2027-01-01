using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.InsiderTrading.Repositories.Holdings.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services.Signals;

/// <summary>
/// Insiders' common shares in each issuer as of a quarter end, each holding once
/// (<see cref="InsiderHoldings"/>), from the Forms 3, 4 and 5 filed by that day and restated onto the
/// quarter's basis. A report older than <see cref="MaximumAgeMonths"/> has left the count, and a
/// 13F filer's block is an institution's, whoever else reports it.
/// </summary>
internal static class InsiderSharesAsOfLoader
{
    /// <summary>An insider silent this long before the date no longer counts.</summary>
    public const int MaximumAgeMonths = 24;

    // An issuer files about 100 reports in the window, so this bounds the rows held at once.
    private const int IssuerChunkSize = 250;
    private const int AccessionChunkSize = 2_000;

    public static async Task<Dictionary<Guid, InsiderHoldingsCount>> Load(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyDictionary<string, string> institutions,
        IReadOnlyDictionary<Guid, List<StockSplit>> primarySplits,
        CancellationToken cancellationToken
    )
    {
        var counts = new Dictionary<Guid, InsiderHoldingsCount>();
        var directory = InsiderHolderDirectory.OfInstitutions(
            institutions.Select(filer => (filer.Key, filer.Value))
        );
        var institutionCiks = institutions.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var chunk in issuerIds.Chunk(IssuerChunkSize))
        {
            var rows = await LoadRows(dbContext, reportDate, chunk, cancellationToken);
            var owners = await LoadOwners(dbContext, rows, cancellationToken);
            var attributions = await LoadAttributions(dbContext, rows, cancellationToken);
            var issuers = await LoadIssuers(dbContext, chunk, cancellationToken);
            foreach (var issuer in rows.GroupBy(row => row.EquityIssuerId))
            {
                // An amended trade no original could be told for counts nowhere.
                var counted = issuer
                    .GroupBy(row => (row.InsiderOwnerId, InsiderFilingFamilies.KeyOf(row)))
                    .SelectMany(family =>
                    {
                        var accessions = family.Select(row => row.AccessionNumber).ToHashSet();
                        return family.Where(row =>
                            !InsiderFilingFamilies.IsUnresolved(row, accessions)
                        );
                    });
                // A row without an accession stands alone.
                var filings = counted
                    .GroupBy(row => (row.InsiderOwnerId, row.AccessionNumber ?? row.Id.ToString()))
                    .Select(filing =>
                    {
                        var owner = owners[filing.Key.InsiderOwnerId];
                        var attribution = attributions.GetValueOrDefault(filing.Key.Item2);
                        return new InsiderHoldingsFiling
                        {
                            OwnerCik = owner.Cik,
                            OwnerName = owner.Name,
                            ReportingOwners = attribution?.ReportingOwners,
                            Notes = attribution?.HoldingNotes,
                            Family = InsiderFilingFamilies.KeyOf(filing.First()),
                            Rows = filing.ToList(),
                        };
                    })
                    .ToList();
                var count = InsiderHoldings.Count(
                    filings,
                    issuers[issuer.Key],
                    directory,
                    institutionCiks,
                    primarySplits.GetValueOrDefault(issuer.Key) ?? []
                );
                if (count.Shares > 0)
                    counts[issuer.Key] = count;
            }
        }
        return counts;
    }

    // Only the columns the holding rules read, and only rows dated by the quarter end, so a filing
    // that spans it closes at its last trade inside. A report filed later was not known that day.
    private static Task<List<InsiderTransaction>> LoadRows(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        Guid[] issuers,
        CancellationToken cancellationToken
    )
    {
        var earliest = reportDate.AddMonths(-MaximumAgeMonths);
        return dbContext
            .Set<InsiderTransaction>()
            .AsNoTracking()
            .Where(row =>
                issuers.Contains(row.EquityIssuerId)
                && row.SecurityKind == InsiderSecurityKind.NonDerivative
                && row.TransactionDate <= reportDate
                && row.TransactionDate > earliest
                && row.FilingDate <= reportDate
            )
            .Select(row => new InsiderTransaction
            {
                Id = row.Id,
                InsiderOwnerId = row.InsiderOwnerId,
                EquityIssuerId = row.EquityIssuerId,
                FilingDate = row.FilingDate,
                TransactionDate = row.TransactionDate,
                TransactionCode = row.TransactionCode,
                Shares = row.Shares,
                FiledShares = row.FiledShares,
                AcquiredDisposed = row.AcquiredDisposed,
                SharesOwnedAfter = row.SharesOwnedAfter,
                FiledSharesAfter = row.FiledSharesAfter,
                OwnershipNature = row.OwnershipNature,
                NatureOfOwnership = row.NatureOfOwnership,
                OwnershipNatureFootnoteIds = row.OwnershipNatureFootnoteIds,
                BalanceFootnoteIds = row.BalanceFootnoteIds,
                SecurityTitle = row.SecurityTitle,
                AccessionNumber = row.AccessionNumber,
                TransactionOrder = row.TransactionOrder,
                FilingForm = row.FilingForm,
                IsAmendment = row.IsAmendment,
                OriginalFilingDate = row.OriginalFilingDate,
                SupersededAccessionNumber = row.SupersededAccessionNumber,
                RepeatOfAccessionNumber = row.RepeatOfAccessionNumber,
                SecurityKind = row.SecurityKind,
            })
            .ToListAsync(cancellationToken);
    }

    private static async Task<Dictionary<Guid, InsiderHoldingsIssuer>> LoadIssuers(
        EquiblesFinancialDbContext dbContext,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        var issuers = await dbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .Where(issuer => ids.Contains(issuer.Id))
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Name,
                issuer.Cik,
                issuer.SecondaryCiks,
            })
            .ToListAsync(cancellationToken);
        return issuers.ToDictionary(
            issuer => issuer.Id,
            issuer => new InsiderHoldingsIssuer(
                issuer.Name,
                issuer
                    .SecondaryCiks.Append(issuer.Cik)
                    .Select(CikNormalizer.Canonicalize)
                    .Where(cik => cik != null)
                    .ToHashSet(StringComparer.Ordinal)
            )
        );
    }

    private static async Task<Dictionary<Guid, (string Cik, string Name)>> LoadOwners(
        EquiblesFinancialDbContext dbContext,
        List<InsiderTransaction> rows,
        CancellationToken cancellationToken
    )
    {
        var ids = rows.Select(row => row.InsiderOwnerId).Distinct().ToList();
        var owners = await dbContext
            .Set<InsiderOwner>()
            .AsNoTracking()
            .Where(owner => ids.Contains(owner.Id))
            .Select(owner => new
            {
                owner.Id,
                owner.OwnerCik,
                owner.Name,
            })
            .ToListAsync(cancellationToken);
        // A malformed CIK still tells owners apart.
        return owners.ToDictionary(
            owner => owner.Id,
            owner => (CikNormalizer.Canonicalize(owner.OwnerCik) ?? owner.OwnerCik, owner.Name)
        );
    }

    private static async Task<Dictionary<string, InsiderFiling>> LoadAttributions(
        EquiblesFinancialDbContext dbContext,
        List<InsiderTransaction> rows,
        CancellationToken cancellationToken
    )
    {
        var filings = new Dictionary<string, InsiderFiling>(StringComparer.Ordinal);
        var accessions = rows.Select(row => row.AccessionNumber)
            .Where(accession => accession != null)
            .Distinct();
        foreach (var chunk in accessions.Chunk(AccessionChunkSize))
        {
            var loaded = await dbContext
                .Set<InsiderFiling>()
                .AsNoTracking()
                .Where(filing =>
                    chunk.Contains(filing.AccessionNumber) && filing.ReportingOwners != null
                )
                .Select(filing => new InsiderFiling
                {
                    AccessionNumber = filing.AccessionNumber,
                    ReportingOwners = filing.ReportingOwners,
                    HoldingNotes = filing.HoldingNotes,
                })
                .ToListAsync(cancellationToken);
            foreach (var filing in loaded)
                filings[filing.AccessionNumber] = filing;
        }
        return filings;
    }
}
