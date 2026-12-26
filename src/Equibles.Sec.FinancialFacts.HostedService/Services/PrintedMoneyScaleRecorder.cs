using System.Text.Json;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Records what a European inline report's printed units say about the scale of its money tags
/// (<see cref="PrintedMoneyScale"/>). It changes no fact and keeps none out of the store: the verdicts show how often the
/// check is right before anything depends on it. An xBRL-JSON copy prints nothing, so it gets no verdict.
/// </summary>
/// <remarks>
/// The ledger of refusals keeps one row per report. A row there belongs to a fact, so the report's largest money figure
/// of its newest period holds it. Run it while the issuer is held (<see cref="BalanceSheetRefusalGate.Hold"/>).
/// </remarks>
[Service]
public class PrintedMoneyScaleRecorder
{
    /// <summary>
    /// Recorded with each verdict; raise it when a verdict can change on the same report. It counts from 101, apart from
    /// the version of the balance sheet evaluator: a check that finds refused figures by that version, to see that none
    /// is still stored, would take every judged report for one.
    /// </summary>
    internal const int Version = 101;

    private const int TextMaxLength = 60;

    private static readonly JsonSerializerOptions EvidenceJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PrintedMoneyScaleRecorder> _logger;
    private readonly TimeProvider _timeProvider;

    public PrintedMoneyScaleRecorder(
        IServiceScopeFactory scopeFactory,
        ILogger<PrintedMoneyScaleRecorder> logger,
        TimeProvider timeProvider = null
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Replaces the report's verdict. A report without a money figure to store has nothing to judge.</summary>
    internal async Task Record(
        Document document,
        PrintedMoneyScaleReading reading,
        IReadOnlyCollection<FinancialFact> facts,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var holder = facts
            .Where(fact => PerShareScale.IsMoney(fact.Unit))
            .OrderByDescending(fact => fact.PeriodEnd)
            .ThenBy(fact => fact.DimensionsKey.Length)
            .ThenByDescending(fact => Math.Abs(fact.Value))
            .ThenBy(fact => fact.FinancialConceptId)
            .FirstOrDefault();
        await dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                // A retried attempt starts from nothing the failed one tracked.
                dbContext.ChangeTracker.Clear();
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                await dbContext
                    .Set<FinancialFactRefusal>()
                    .Where(row =>
                        row.EquityIssuerId == document.EquityIssuerId
                        && row.AccessionNumber == document.AccessionNumber
                        && row.Rule == nameof(PrintedMoneyScaleRule.PrintedMoneyScale)
                    )
                    .ExecuteDeleteAsync(cancellationToken);
                if (holder != null)
                {
                    dbContext.Add(Row(holder, reading));
                    await dbContext.SaveChangesAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
            });
        if (reading.Verdict == PrintedMoneyScaleVerdict.Contradicted)
            _logger.LogWarning(
                "Document {DocumentId} ({Accession}) tags its money a factor of 10^{Factor} off the unit it prints, in "
                    + "{Contradicting} of {Figures} figures. Recorded only: the figures are stored as tagged.",
                document.Id,
                document.AccessionNumber,
                reading.Factor,
                reading.Contradicting,
                reading.Figures
            );
    }

    private FinancialFactRefusal Row(FinancialFact holder, PrintedMoneyScaleReading reading) =>
        new()
        {
            EquityIssuerId = holder.EquityIssuerId,
            FinancialConceptId = holder.FinancialConceptId,
            DocumentId = holder.DocumentId,
            Unit = holder.Unit,
            PeriodType = holder.PeriodType,
            PeriodStart = holder.PeriodStart,
            PeriodEnd = holder.PeriodEnd,
            Value = holder.Value,
            FiscalYear = holder.FiscalYear,
            FiscalPeriod = holder.FiscalPeriod,
            Form = holder.Form,
            FiledDate = holder.FiledDate,
            AccessionNumber = holder.AccessionNumber,
            Frame = holder.Frame,
            DimensionsKey = holder.DimensionsKey,
            Source = holder.Source,
            Rule = nameof(PrintedMoneyScaleRule.PrintedMoneyScale),
            Evidence = JsonSerializer.Serialize(
                new
                {
                    Verdict = reading.Verdict.ToString(),
                    Silence = reading.Silence.ToString(),
                    reading.Factor,
                    reading.Figures,
                    reading.Bound,
                    reading.Agreeing,
                    reading.Contradicting,
                    reading.ContradictingStatements,
                    Examples = reading.Examples.Select(example => new
                    {
                        example.Fact.Tag,
                        example.Fact.Unit,
                        Date = example.Fact.PeriodEnd.ToString("yyyy-MM-dd"),
                        Printed = Sample(example.Text),
                        PrintedUnit = Sample(example.Unit.Text),
                        example.Fact.FiledScale,
                        example.Fact.Value,
                    }),
                },
                EvidenceJson
            ),
            EvaluatorVersion = Version,
            RefusedAt = _timeProvider.GetUtcNow().UtcDateTime,
        };

    private static string Sample(string text) =>
        text.Length <= TextMaxLength ? text : text[..TextMaxLength];
}
