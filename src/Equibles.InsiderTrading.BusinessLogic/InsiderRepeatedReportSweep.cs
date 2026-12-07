using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.InsiderTrading.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// Marks the repeated reports stored before ingestion marked them
/// (<see cref="InsiderRepeatedReports"/>): every issuer and lead owner with a trade two of the
/// owner's filings both count is walked through the same rule ingestion applies. A finite repair:
/// the worker runs it until one full pass completes, then never again, since ingestion marks
/// every new filing.
/// </summary>
[Service]
public class InsiderRepeatedReportSweep
{
    private const int SaveEvery = 200;

    private readonly InsiderTransactionRepository _transactionRepository;
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly ILogger<InsiderRepeatedReportSweep> _logger;

    public InsiderRepeatedReportSweep(
        InsiderTransactionRepository transactionRepository,
        EquiblesFinancialDbContext dbContext,
        ILogger<InsiderRepeatedReportSweep> logger
    )
    {
        _transactionRepository = transactionRepository;
        _dbContext = dbContext;
        _logger = logger;
    }

    /// <summary>Walks every candidate once and returns how many rows it marked.</summary>
    public async Task<int> Run(CancellationToken cancellationToken = default)
    {
        if (_dbContext.Database.IsRelational())
            _dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));

        var candidates = await _transactionRepository
            .GetRepeatCandidates()
            .OrderBy(candidate => candidate.EquityIssuerId)
            .ThenBy(candidate => candidate.InsiderOwnerId)
            .ToListAsync(cancellationToken);
        var marked = 0;
        foreach (var chunk in candidates.Chunk(SaveEvery))
        {
            foreach (var candidate in chunk)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rows = await _transactionRepository
                    .GetOwnerTradesAtIssuer(candidate.InsiderOwnerId, candidate.EquityIssuerId)
                    .ToListAsync(cancellationToken);
                marked += InsiderRepeatedReports.Mark(rows).Count;
            }
            await _transactionRepository.SaveChanges();
            _dbContext.ChangeTracker.Clear();
        }

        _logger.LogInformation(
            "Insider repeated-report sweep: {Marked} row(s) marked across {Candidates} issuer/owner pair(s)",
            marked,
            candidates.Count
        );
        return marked;
    }
}
