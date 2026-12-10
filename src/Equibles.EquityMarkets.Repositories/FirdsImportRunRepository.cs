using Equibles.Data;
using Equibles.EquityMarkets.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.Repositories;

public class FirdsImportRunRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<FirdsImportRun>(dbContext)
{
    public Task<bool> Exists(
        string authority,
        string fileName,
        CancellationToken cancellationToken = default
    ) =>
        GetAll()
            .AnyAsync(
                row => row.Authority == authority && row.FileName == fileName,
                cancellationToken
            );

    // Each CFI category ('E', 'C') has its own full sets, named FULINS_{category}_*.
    public Task<DateOnly?> GetLatestFullPublication(
        string authority,
        char category,
        CancellationToken cancellationToken = default
    ) =>
        FullRuns(authority, category)
            .Select(row => (DateOnly?)row.PublishedOn)
            .MaxAsync(cancellationToken);

    public Task<bool> HasFullImport(
        string authority,
        char category = 'E',
        CancellationToken cancellationToken = default
    ) => FullRuns(authority, category).AnyAsync(cancellationToken);

    // A coverage marker is a run row that names no file: it records which covered venue set the stored full sets
    // were last read for.
    public const string CoveragePrefix = "COVERED_";

    public async Task SetCoverage(
        string authority,
        string marker,
        CancellationToken cancellationToken = default
    )
    {
        var earlier = await GetAll()
            .Where(row => row.Authority == authority && row.FileName.StartsWith(CoveragePrefix))
            .ToListAsync(cancellationToken);
        Delete(earlier);
        var now = DateTime.UtcNow;
        Add(
            new FirdsImportRun
            {
                Authority = authority,
                Kind = FirdsFileKind.Full,
                FileName = marker,
                PublishedOn = DateOnly.FromDateTime(now),
                ImportedAt = now,
            }
        );
        await SaveChanges();
    }

    private IQueryable<FirdsImportRun> FullRuns(string authority, char category)
    {
        var prefix = "FULINS_" + category + "_";
        return GetAll()
            .Where(row =>
                row.Authority == authority
                && row.Kind == FirdsFileKind.Full
                && row.FileName.StartsWith(prefix)
            );
    }
}
