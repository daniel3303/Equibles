using Equibles.Core.AutoWiring;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

[Service]
public class FinraImportPartitionTracker
{
    private readonly FinraImportPartitionRepository _repository;

    public FinraImportPartitionTracker(FinraImportPartitionRepository repository)
    {
        _repository = repository;
    }

    public Task<Dictionary<DateOnly, FinraImportPartition>> GetCompleted(
        string dataset,
        string scopeKey,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    )
    {
        return _repository
            .GetRange(dataset, scopeKey, startDate, endDate)
            .ToDictionaryAsync(partition => partition.PartitionDate, cancellationToken);
    }

    public Task<bool> IsCompleted(
        string dataset,
        string scopeKey,
        DateOnly partitionDate,
        CancellationToken cancellationToken
    )
    {
        return _repository
            .GetPartition(dataset, scopeKey, partitionDate)
            .AnyAsync(cancellationToken);
    }

    /// <summary>
    /// The scopes each date of a dataset is complete for, in one query, for an import whose scope
    /// differs from date to date.
    /// </summary>
    public async Task<ILookup<DateOnly, string>> GetCompletedScopeKeysByDate(
        string dataset,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    )
    {
        var completed = await _repository
            .GetRangeByDataset(dataset, startDate, endDate)
            .Select(partition => new { partition.PartitionDate, partition.ScopeKey })
            .ToListAsync(cancellationToken);
        return completed.ToLookup(row => row.PartitionDate, row => row.ScopeKey);
    }

    public async Task MarkImported(
        string dataset,
        string scopeKey,
        DateOnly partitionDate,
        DateTime importedAt,
        CancellationToken cancellationToken
    )
    {
        var partition = await _repository
            .GetPartition(dataset, scopeKey, partitionDate)
            .FirstOrDefaultAsync(cancellationToken);
        if (partition == null)
        {
            _repository.Add(
                new FinraImportPartition
                {
                    Dataset = dataset,
                    ScopeKey = scopeKey,
                    PartitionDate = partitionDate,
                    FirstImportedAt = importedAt,
                    ImportedAt = importedAt,
                }
            );
        }
        else
        {
            partition.FirstImportedAt ??= partition.ImportedAt;
            partition.ImportedAt = importedAt;
        }

        await _repository.SaveChanges();
    }
}
