using Equibles.Core.AutoWiring;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Classifies again the stored statements whose kind an older
/// <see cref="ReportedStatementKindClassifier.CurrentVersion"/> decided, from their stored title and
/// payload. The parser version stays as it is, since readers refuse every statement below it until
/// the whole corpus is parsed again.
/// </summary>
[Service]
public class ReportedStatementKindSweep
{
    private readonly ReportedFinancialStatementRepository _statementRepository;

    public ReportedStatementKindSweep(ReportedFinancialStatementRepository statementRepository)
    {
        _statementRepository = statementRepository;
    }

    public Task<bool> AnyDue(CancellationToken cancellationToken) =>
        _statementRepository
            .GetAll()
            .AnyAsync(
                s => s.KindVersion < ReportedStatementKindClassifier.CurrentVersion,
                cancellationToken
            );

    /// <summary>
    /// Classifies the next due statements after <paramref name="after"/> in key order. Its last key
    /// is null once no statement follows.
    /// </summary>
    public async Task<(Guid? Last, int Classified, int Changed)> ClassifyNext(
        Guid after,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        var batch = await _statementRepository
            .GetAll()
            .Where(s =>
                s.KindVersion < ReportedStatementKindClassifier.CurrentVersion
                && s.Id.CompareTo(after) > 0
            )
            .OrderBy(s => s.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        if (batch.Count == 0)
            return (null, 0, 0);

        var changed = 0;
        foreach (var statement in batch)
        {
            // Version 0 stored the kind both titles name, which the short one alone can miss.
            var named =
                statement.KindVersion == 0
                    ? statement.Kind
                    : statement.TitleKind
                        ?? ReportedStatementKindClassifier.ClassifyTitle(
                            statement.RoleShortName,
                            null
                        );
            var kind = ReportedStatementKindClassifier.Classify(
                named,
                statement.RoleShortName,
                JsonConvert.DeserializeObject<ReportedStatementPayload>(statement.Payload)
            );
            if (kind != statement.Kind)
                changed++;
            statement.Kind = kind;
            statement.TitleKind = named;
            statement.IsLimitedScope = ReportedStatementKindClassifier.IsLimitedScope(
                statement.RoleShortName
            );
            statement.KindVersion = ReportedStatementKindClassifier.CurrentVersion;
        }
        await _statementRepository.SaveChanges();
        return (batch[^1].Id, batch.Count, changed);
    }
}
