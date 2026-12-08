using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Stores a held issuer's Regulation Crowdfunding notices when the scraper is configured to sync
/// them from its feed. The forms are not synced by default: crowdfunding issuers are private
/// companies, so the market-wide daily-index reader owns them and both paths dedupe on accession.
/// </summary>
public class CrowdfundingFilingProcessor : IFilingProcessor
{
    private readonly IServiceScopeFactory _scopeFactory;

    public CrowdfundingFilingProcessor(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public bool CanProcess(DocumentType documentType) =>
        documentType != null && CrowdfundingNoticeParser.Forms.Contains(documentType);

    public async Task<HashSet<string>> FilterKnownAccessions(
        IReadOnlyCollection<string> accessionNumbers
    )
    {
        if (accessionNumbers.Count == 0)
            return [];

        await using var scope = _scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<CrowdfundingOfferingRepository>();
        var known = await repository
            .GetByAccessionNumbers(accessionNumbers)
            .Select(o => o.AccessionNumber)
            .ToListAsync();
        return known.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<bool> Process(FilingData filing, EquityIssuer company)
    {
        var companyId = company.Id;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<CrowdfundingOfferingRepository>();
        if (await repository.GetByAccessionNumbers([filing.AccessionNumber]).AnyAsync())
            return false;

        var ingester = scope.ServiceProvider.GetRequiredService<CrowdfundingNoticeIngester>();
        if (await ingester.Stage(filing, companyId, default) != OfferingNoticeOutcome.Stored)
            return false;

        await repository.SaveChanges();
        var fileNumbers = await repository
            .GetByAccessionNumbers([filing.AccessionNumber])
            .Where(o => o.FileNumber != null)
            .Select(o => o.FileNumber)
            .ToListAsync();
        await OfferingNoticeChains.RecomputeCrowdfunding(repository, fileNumbers, default);
        return true;
    }
}
