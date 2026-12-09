using Equibles.Data;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.HostedService.Extensions;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>Regulation Crowdfunding notices from every filer, read from EDGAR's daily index.</summary>
public class CrowdfundingNoticeLane : IOfferingNoticeLane
{
    private readonly CrowdfundingNoticeIngester _ingester;
    private readonly CrowdfundingOfferingRepository _repository;
    private readonly EquiblesFinancialDbContext _dbContext;

    public CrowdfundingNoticeLane(
        CrowdfundingNoticeIngester ingester,
        CrowdfundingOfferingRepository repository,
        EquiblesFinancialDbContext dbContext
    )
    {
        _ingester = ingester;
        _repository = repository;
        _dbContext = dbContext;
    }

    public string Name => "Crowdfunding";

    public IReadOnlySet<string> EdgarForms { get; } =
        CrowdfundingNoticeParser
            .Forms.Select(form => form.DisplayName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Regulation Crowdfunding took effect on 16 May 2016.
    public DateOnly EarliestDay => new(2016, 5, 16);

    public int RequestsPerNotice => CrowdfundingNoticeIngester.RequestsPerNotice;

    public async Task<HashSet<string>> FilterSettled(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        var stored = await _repository
            .GetByAccessionNumbers(accessionNumbers)
            .Select(o => o.AccessionNumber)
            .ToListAsync(cancellationToken);
        return stored.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Only this reader stores crowdfunding notices, always in full.
    public Task<IReadOnlyList<EdgarDailyIndexEntry>> UnreadStored(
        int max,
        CancellationToken cancellationToken
    ) => Task.FromResult<IReadOnlyList<EdgarDailyIndexEntry>>([]);

    public Task<OfferingNoticeOutcome> Stage(
        EdgarDailyIndexEntry entry,
        HeldIssuerCiks heldIssuers,
        CancellationToken cancellationToken
    ) => _ingester.Stage(entry.ToFilingData(), heldIssuers.Find(entry.Cik), cancellationToken);

    public async Task<bool> Commit(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        if (!await OfferingNoticeCommit.TrySave(_dbContext, cancellationToken))
            return false;

        var fileNumbers = await _repository
            .GetByAccessionNumbers(accessionNumbers)
            .Where(o => o.FileNumber != null)
            .Select(o => o.FileNumber)
            .Distinct()
            .ToListAsync(cancellationToken);
        await OfferingNoticeChains.RecomputeCrowdfunding(
            _repository,
            fileNumbers,
            cancellationToken
        );
        _dbContext.ChangeTracker.Clear();
        return true;
    }

    public async Task<int> LinkHeldIssuers(
        HeldIssuerCiks heldIssuers,
        CancellationToken cancellationToken
    )
    {
        if (heldIssuers.Ciks.Count == 0)
            return 0;

        var unlinked = await _repository
            .GetUnlinkedByFilerCiks([.. heldIssuers.Ciks])
            .ToListAsync(cancellationToken);
        foreach (var notice in unlinked)
            notice.EquityIssuerId = heldIssuers.Find(notice.FilerCik);

        await _repository.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        return unlinked.Count;
    }
}
