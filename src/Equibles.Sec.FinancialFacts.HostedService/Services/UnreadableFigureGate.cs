using System.Text.Json;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Withdraws what an earlier read stored from a European report's text the reader now refuses: the refusal gives no fact,
/// so nothing would replace the wrong row. The withdrawn figure stays in <see cref="FinancialFactRefusal"/>.
/// </summary>
/// <remarks>
/// Run it while the issuer is held (<see cref="BalanceSheetRefusalGate.Hold"/>). Rows are found by accession and
/// <see cref="EsefXbrlOwnership"/>.
/// </remarks>
[Service]
public class UnreadableFigureGate
{
    /// <summary>Recorded with each refusal; raise it when the reader refuses other texts.</summary>
    private const int Version = 1;

    private const string PerShareSuffix = "/shares";
    private const int TextMaxLength = 40;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<UnreadableFigureGate> _logger;
    private readonly TimeProvider _timeProvider;

    public UnreadableFigureGate(
        IServiceScopeFactory scopeFactory,
        ILogger<UnreadableFigureGate> logger,
        TimeProvider timeProvider = null
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// The refused figures an earlier read may have stored: consolidated, read as a number then, and stated nowhere else
    /// in the report in a text that can be read.
    /// </summary>
    internal static List<UnreadableXbrlFigure> Withdrawable(
        IReadOnlyCollection<UnreadableXbrlFigure> unreadable,
        IEnumerable<ParsedXbrlFact> read
    )
    {
        if (unreadable.Count == 0)
            return [];
        var stated = read.Select(Key).ToHashSet();
        return unreadable
            .Where(figure =>
                figure.Fact.Dimensions.Count == 0
                && figure.Fact.EarlierReadValue != null
                && !stated.Contains(Key(figure.Fact))
            )
            .ToList();
    }

    internal async Task Withdraw(
        Document document,
        IReadOnlyCollection<UnreadableXbrlFigure> figures,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var withdrawn = await dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                // A retried attempt starts from nothing the failed one tracked.
                dbContext.ChangeTracker.Clear();
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                var count = 0;
                foreach (var figure in figures)
                    count += await Withdraw(dbContext, document, figure, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return count;
            });
        if (withdrawn > 0)
            _logger.LogWarning(
                "Withdrew {Count} stored figure(s) of document {DocumentId} ({Accession}): an earlier read took them from "
                    + "text that does not fit its number format.",
                withdrawn,
                document.Id,
                document.AccessionNumber
            );
    }

    private async Task<int> Withdraw(
        EquiblesFinancialDbContext dbContext,
        Document document,
        UnreadableXbrlFigure figure,
        CancellationToken cancellationToken
    )
    {
        if (
            !XbrlFactExtractionService.TryResolveConcept(figure.Fact, out var taxonomy, out var tag)
        )
            return 0;
        var filed = figure.Fact;
        var earlier = filed.EarlierReadValue!.Value;
        // PerShareCurrency may have stored a per-share figure under the report's own currency.
        var perShare = filed.Unit?.EndsWith(PerShareSuffix, StringComparison.Ordinal) == true;
        var stored = dbContext
            .Set<FinancialFact>()
            .Where(EsefXbrlOwnership.Fact)
            .Where(fact =>
                fact.EquityIssuerId == document.EquityIssuerId
                && fact.FinancialConcept.Taxonomy == taxonomy
                && fact.FinancialConcept.Tag == tag
                && (
                    fact.Unit == filed.Unit
                    || perShare && EF.Functions.Like(fact.Unit, "___/shares")
                )
                && fact.PeriodStart == filed.PeriodStart
                && fact.PeriodEnd == filed.PeriodEnd
                && fact.AccessionNumber == document.AccessionNumber
                && (fact.DocumentId == null || fact.DocumentId == document.Id)
                && fact.DimensionsKey == ""
                && fact.Value == earlier
            );
        var rows = await stored.AsNoTracking().ToListAsync(cancellationToken);
        // Another gate may hold the same wrong value back and would store it again.
        var refused = await dbContext
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .Where(EsefXbrlOwnership.Refusal)
            .Where(row =>
                row.EquityIssuerId == document.EquityIssuerId
                && row.FinancialConcept.Taxonomy == taxonomy
                && row.FinancialConcept.Tag == tag
                && (row.Unit == filed.Unit || perShare && EF.Functions.Like(row.Unit, "___/shares"))
                && row.PeriodStart == filed.PeriodStart
                && row.PeriodEnd == filed.PeriodEnd
                && row.AccessionNumber == document.AccessionNumber
                && (row.DocumentId == null || row.DocumentId == document.Id)
                && row.DimensionsKey == ""
                && row.Value == earlier
                && row.Rule != nameof(UnreadableFigureRule.UnreadableFigure)
            )
            .ToListAsync(cancellationToken);
        var withdrawn = rows.Concat(refused.Select(row => row.ToFact()))
            .DistinctBy(fact => (fact.FinancialConceptId, fact.Unit))
            .ToList();
        var count = 0;
        foreach (var fact in withdrawn)
        {
            if (await Record(dbContext, document, fact, figure, cancellationToken) == 0)
                continue;
            await stored.Where(row => row.Unit == fact.Unit).ExecuteDeleteAsync(cancellationToken);
            var refusedIds = refused
                .Where(row => row.Unit == fact.Unit)
                .Select(row => row.Id)
                .ToList();
            await dbContext
                .Set<FinancialFactRefusal>()
                .Where(EsefXbrlOwnership.Refusal)
                .Where(row => refusedIds.Contains(row.Id))
                .ExecuteDeleteAsync(cancellationToken);
            count++;
        }
        return count;
    }

    private async Task<int> Record(
        EquiblesFinancialDbContext dbContext,
        Document document,
        FinancialFact fact,
        UnreadableXbrlFigure figure,
        CancellationToken cancellationToken
    )
    {
        // A row an older release stored again after an earlier withdrawal.
        await dbContext
            .Set<FinancialFactRefusal>()
            .Where(EsefXbrlOwnership.Refusal)
            .Where(row =>
                row.EquityIssuerId == fact.EquityIssuerId
                && row.FinancialConceptId == fact.FinancialConceptId
                && row.Unit == fact.Unit
                && row.PeriodStart == fact.PeriodStart
                && row.PeriodEnd == fact.PeriodEnd
                && row.AccessionNumber == fact.AccessionNumber
                && (row.DocumentId == null || row.DocumentId == document.Id)
                && row.DimensionsKey == ""
                && row.Rule == nameof(UnreadableFigureRule.UnreadableFigure)
            )
            .ExecuteDeleteAsync(cancellationToken);
        return await FinancialFactStorage
            .InsertRefusals(
                dbContext,
                [
                    new FinancialFactRefusal
                    {
                        EquityIssuerId = fact.EquityIssuerId,
                        FinancialConceptId = fact.FinancialConceptId,
                        DocumentId = fact.DocumentId,
                        Unit = fact.Unit,
                        PeriodType = fact.PeriodType,
                        PeriodStart = fact.PeriodStart,
                        PeriodEnd = fact.PeriodEnd,
                        Value = fact.Value,
                        FiscalYear = fact.FiscalYear,
                        FiscalPeriod = fact.FiscalPeriod,
                        Form = fact.Form,
                        FiledDate = fact.FiledDate,
                        AccessionNumber = fact.AccessionNumber,
                        Frame = fact.Frame,
                        DimensionsKey = fact.DimensionsKey,
                        Source = fact.Source,
                        Rule = nameof(UnreadableFigureRule.UnreadableFigure),
                        Evidence = JsonSerializer.Serialize(
                            new
                            {
                                tag = figure.Fact.Tag,
                                format = figure.Fact.FiledFormat,
                                text = Sample(figure.Text),
                                scale = figure.Fact.FiledScale,
                            }
                        ),
                        EvaluatorVersion = Version,
                        RefusedAt = _timeProvider.GetUtcNow().UtcDateTime,
                    },
                ]
            )
            .RunAsync(cancellationToken);
    }

    /// <summary>The start of a printed text, short enough for a log line or a ledger row.</summary>
    internal static string Sample(string text) =>
        text.Length <= TextMaxLength ? text : text[..TextMaxLength];

    private static (object Slot, string Unit) Key(ParsedXbrlFact fact) =>
        (PerShareCurrency.Slot(fact), fact.Unit);
}
