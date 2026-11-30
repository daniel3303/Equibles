using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Data.Models.Taxonomies;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic;

// Files a company under the industry and sector a price source names. The taxonomy grows by name, matched without
// regard to case, since sources use a small, stable vocabulary.
[Service]
public class IndustryClassificationManager
{
    private const int MaxNameLength = 128;

    private readonly EquityIssuerRepository _issuerRepository;
    private readonly IndustryRepository _industryRepository;
    private readonly SectorRepository _sectorRepository;

    public IndustryClassificationManager(
        EquityIssuerRepository issuerRepository,
        IndustryRepository industryRepository,
        SectorRepository sectorRepository
    )
    {
        _issuerRepository = issuerRepository;
        _industryRepository = industryRepository;
        _sectorRepository = sectorRepository;
    }

    // An industry already filed under a sector keeps it, whatever sector this source names. False when the source
    // names no usable industry or the company already sits in it.
    public async Task<bool> Classify(
        EquityListing listing,
        string sectorName,
        string industryName,
        CancellationToken cancellationToken
    )
    {
        industryName = industryName?.Trim();
        sectorName = sectorName?.Trim();
        if (string.IsNullOrEmpty(industryName) || industryName.Length > MaxNameLength)
            return false;
        if (sectorName?.Length is 0 or > MaxNameLength)
            sectorName = null;

        var issuer = await _issuerRepository
            .GetAll()
            .SingleOrDefaultAsync(
                candidate => candidate.Id == listing.Security.EquityIssuerId,
                cancellationToken
            );
        if (issuer == null)
            return false;

        var sector =
            sectorName == null
                ? null
                : await _sectorRepository
                    .GetAll()
                    .FirstOrDefaultAsync(
                        candidate => candidate.Name.ToLower() == sectorName.ToLower(),
                        cancellationToken
                    );
        if (sectorName != null && sector == null)
        {
            sector = new Sector { Name = sectorName };
            _sectorRepository.Add(sector);
        }

        var industry = await _industryRepository
            .GetAll()
            .FirstOrDefaultAsync(
                candidate => candidate.Name.ToLower() == industryName.ToLower(),
                cancellationToken
            );
        if (industry == null)
        {
            industry = new Industry { Name = industryName, SectorId = sector?.Id };
            _industryRepository.Add(industry);
        }
        else if (industry.SectorId == null && sector != null)
            industry.SectorId = sector.Id;

        var changed = issuer.IndustryId != industry.Id;
        issuer.IndustryId = industry.Id;
        await _issuerRepository.SaveChanges();
        return changed;
    }
}
