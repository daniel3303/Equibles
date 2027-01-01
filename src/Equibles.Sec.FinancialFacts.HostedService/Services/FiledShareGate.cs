using System.Text.Json;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Applies <see cref="FiledShareFigures"/> to an issuer's SEC facts. A figure it corrects is stored corrected and one it
/// withholds is not stored; either way <see cref="FinancialFactRefusal"/> keeps it as filed.
/// </summary>
/// <remarks>
/// Every call judges the issuer's whole set at the filed values, which the store and the ledger hold between them, and
/// brings both to the verdicts. So the order the filings arrive in never matters, a verdict its evidence no longer
/// supports is undone, and the facts stored before the rule existed are corrected at the issuer's next visit
/// (<see cref="JudgeStored"/>). Call it while the issuer is held (<see cref="BalanceSheetRefusalGate.Hold"/>).
/// </remarks>
[Service]
public class FiledShareGate
{
    private static readonly string[] Rules = Enum.GetNames<FiledShareRule>();

    private static readonly JsonSerializerOptions EvidenceJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FiledShareGate> _logger;
    private readonly TimeProvider _timeProvider;

    public FiledShareGate(
        IServiceScopeFactory scopeFactory,
        ILogger<FiledShareGate> logger,
        TimeProvider timeProvider = null
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Judges a Company Facts import before it is stored and returns the facts to store. The import states every filing
    /// in <paramref name="emitted"/> anew: a withheld figure of one that is not among <paramref name="facts"/> is no
    /// longer stated, and a stored one is replaced.
    /// </summary>
    internal Task<List<FinancialFact>> JudgeImport(
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlySet<string> emitted,
        CancellationToken cancellationToken
    ) =>
        Settle(
            issuerId,
            facts,
            replaces: _ => true,
            isGone: fact =>
                emitted.Contains(fact.AccessionNumber)
                && (
                    fact.Source != FinancialFactSource.FilingXbrl
                    || XbrlFactExtractionService.DomesticPeriodicForms.Contains(fact.Form)
                ),
            onlyIncoming: false,
            cancellationToken
        );

    /// <summary>
    /// Judges a filing's fills before they are stored and returns the ones to store. A fill never replaces a stored
    /// value, unless <paramref name="archived"/> names the archived report it was read from: that report replaces its
    /// own rows, and changes no others.
    /// </summary>
    internal Task<List<FinancialFact>> JudgeFills(
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> fills,
        Guid? archived,
        CancellationToken cancellationToken
    ) =>
        Settle(
            issuerId,
            fills,
            replaces: stored => archived != null && stored.DocumentId == archived,
            isGone: _ => false,
            onlyIncoming: archived != null,
            cancellationToken
        );

    /// <summary>Judges what is stored, for a visit that brings nothing new.</summary>
    internal Task JudgeStored(Guid issuerId, CancellationToken cancellationToken) =>
        Settle(
            issuerId,
            [],
            replaces: _ => false,
            isGone: _ => false,
            onlyIncoming: false,
            cancellationToken
        );

    private async Task<List<FinancialFact>> Settle(
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> incoming,
        Func<FinancialFact, bool> replaces,
        Func<FinancialFact, bool> isGone,
        bool onlyIncoming,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var concepts = await ConceptsRead(dbContext, cancellationToken);
        var conceptIds = concepts.Keys.ToList();
        var stored = (
            await dbContext
                .Set<FinancialFact>()
                .AsNoTracking()
                .Where(fact =>
                    fact.EquityIssuerId == issuerId
                    && conceptIds.Contains(fact.FinancialConceptId)
                    && fact.DimensionsKey == ""
                    && BalanceSheetRefusalGate.JudgedSources.Contains(fact.Source)
                )
                .ToListAsync(cancellationToken)
        )
            .Where(FiledShareFigures.Reads)
            .ToDictionary(FactKey.Of);
        var ledger = (
            await dbContext
                .Set<FinancialFactRefusal>()
                .AsNoTracking()
                .Where(row => row.EquityIssuerId == issuerId && Rules.Contains(row.Rule))
                .ToListAsync(cancellationToken)
        ).ToLookup(row => FactKey.Of(row.ToFact()));

        var fresh = incoming
            .Where(fact =>
                concepts.ContainsKey(fact.FinancialConceptId) && FiledShareFigures.Reads(fact)
            )
            .ToDictionary(FactKey.Of);
        var asFiled = AsFiled(stored, ledger, fresh, replaces, isGone);
        if (asFiled.Count == 0 && ledger.Count == 0)
            return [.. incoming];

        var splits = await StockSplitQueries
            .ForIssuers(dbContext, [issuerId])
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var verdicts = FiledShareFigures
            .Judge(asFiled.Values, concepts, splits)
            .ToDictionary(verdict => FactKey.Of(verdict.Fact));

        await Write(
            dbContext,
            [
                .. asFiled
                    .Keys.Concat(ledger.Select(rows => rows.Key))
                    .Distinct()
                    .Where(key => !onlyIncoming || fresh.ContainsKey(key))
                    // What another report stored is not an archived one's to change.
                    .Where(key =>
                        !onlyIncoming || !stored.TryGetValue(key, out var fact) || replaces(fact)
                    )
                    .Select(key => new Change(
                        asFiled.GetValueOrDefault(key),
                        stored.GetValueOrDefault(key),
                        [.. ledger[key]],
                        verdicts.GetValueOrDefault(key),
                        IsIncoming: fresh.ContainsKey(key)
                    )),
            ],
            concepts,
            cancellationToken
        );

        var kept = new List<FinancialFact>(incoming.Count);
        foreach (var fact in incoming)
        {
            if (verdicts.TryGetValue(FactKey.Of(fact), out var verdict))
            {
                if (verdict.Corrected is not { } corrected)
                    continue;
                // A fill that disagrees with the stored value never replaces it, so it is left alone.
                if (fact.Value == verdict.Filed)
                    Correct(fact, verdict.Rule, corrected);
            }
            kept.Add(fact);
        }
        return kept;
    }

    // Each figure once, at the value its filing tags: an import's over the stored one, a stored one over a fill, and for
    // a figure the store holds corrected or not at all, the ledger's.
    private static Dictionary<FactKey, FinancialFact> AsFiled(
        Dictionary<FactKey, FinancialFact> stored,
        ILookup<FactKey, FinancialFactRefusal> ledger,
        Dictionary<FactKey, FinancialFact> fresh,
        Func<FinancialFact, bool> replaces,
        Func<FinancialFact, bool> isGone
    )
    {
        var asFiled = new Dictionary<FactKey, FinancialFact>();
        foreach (var (key, fact) in stored)
        {
            if (fresh.ContainsKey(key) && replaces(fact))
                continue;
            // The import deletes a superseded fill once its own facts are stored.
            if (
                !fresh.ContainsKey(key)
                && fact.Source == FinancialFactSource.FilingXbrl
                && isGone(fact)
            )
                continue;
            var row = ledger[key].FirstOrDefault(row => Corrected(row) == fact.Value);
            asFiled.Add(key, row == null ? fact : At(fact, row.Value));
        }
        foreach (var rows in ledger)
        {
            if (stored.ContainsKey(rows.Key) || fresh.ContainsKey(rows.Key))
                continue;
            // A corrected figure has a stored fact; without one something else removed it, and it stays removed.
            var withheld = rows.FirstOrDefault(row => Corrected(row) == null)?.ToFact();
            if (withheld != null && !isGone(withheld))
                asFiled.Add(rows.Key, withheld);
        }
        foreach (var (key, fact) in fresh)
            if (!asFiled.ContainsKey(key))
                asFiled.Add(key, At(fact, fact.Value));
        return asFiled;
    }

    private async Task Write(
        EquiblesFinancialDbContext dbContext,
        List<Change> changes,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> concepts,
        CancellationToken cancellationToken
    )
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var due = changes
            .Select(change =>
                (
                    Change: change,
                    Row: change.Verdict == null ? null : Row(change.Verdict, concepts, now)
                )
            )
            .Where(item => !IsSettled(item.Change, item.Row))
            .ToList();
        if (due.Count == 0)
            return;

        var linked = due.Select(item => item.Change.Filed?.DocumentId).OfType<Guid>().ToHashSet();
        var documents = await dbContext
            .Set<Document>()
            .Where(document => linked.Contains(document.Id))
            .Select(document => document.Id)
            .ToHashSetAsync(cancellationToken);
        await dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                foreach (var (change, row) in due)
                {
                    var replaced = change.Ledger.Select(old => old.Id).ToList();
                    if (replaced.Count > 0)
                        await dbContext
                            .Set<FinancialFactRefusal>()
                            .Where(old => replaced.Contains(old.Id))
                            .ExecuteDeleteAsync(cancellationToken);
                    if (row != null)
                        await FinancialFactStorage
                            .InsertRefusals(dbContext, [row])
                            .RunAsync(cancellationToken);
                    await Store(dbContext, change, documents, cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
            });

        _logger.LogWarning(
            "Share figures of issuer {IssuerId}: {Corrected} recorded as corrected, {Withheld} as withheld, {Lifted} "
                + "earlier refusals lifted",
            due[0].Change.Filed?.EquityIssuerId ?? due[0].Change.Ledger[0].EquityIssuerId,
            due.Count(item => item.Change.Verdict?.Corrected != null),
            due.Count(item => item.Change.Verdict is { Corrected: null }),
            due.Count(item => item.Change.Verdict == null)
        );
    }

    private static async Task Store(
        EquiblesFinancialDbContext dbContext,
        Change change,
        HashSet<Guid> documents,
        CancellationToken cancellationToken
    )
    {
        if (change.Stored is { } stored)
        {
            var fact = dbContext.Set<FinancialFact>().Where(row => row.Id == stored.Id);
            if (change.Verdict is { Corrected: null })
                await fact.ExecuteDeleteAsync(cancellationToken);
            else if (change.Filed != null && stored.Value != change.Value)
            {
                var value = change.Value;
                var keepsDecimals = change.Verdict?.Rule != FiledShareRule.CorrectedShareCount;
                await fact.ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(row => row.Value, value)
                            .SetProperty(
                                row => row.Decimals,
                                row => keepsDecimals ? row.Decimals : null
                            ),
                    cancellationToken
                );
            }
            return;
        }
        // Lifted, and the caller holds no fact of its own to store for it.
        if (change is { Filed: { } filed, Verdict: null, IsIncoming: false })
        {
            // A document deleted since is no longer a link the fact can keep.
            if (filed.DocumentId is { } id && !documents.Contains(id))
                filed.DocumentId = null;
            await dbContext
                .Set<FinancialFact>()
                .Upsert(filed)
                .On(FinancialFactStorage.ConflictKey)
                .NoUpdate()
                .RunAsync(cancellationToken);
        }
    }

    // Nothing to write: the ledger states this very verdict and the store its value.
    private static bool IsSettled(Change change, FinancialFactRefusal row)
    {
        if (row == null)
            return change.Ledger.Count == 0;
        var isStored =
            change.Stored == null
                ? change.IsIncoming || change.Verdict.Corrected == null
                : change.Verdict.Corrected == change.Stored.Value;
        return isStored
            && change.Ledger.Count == 1
            && change.Ledger[0] is var old
            && old.Rule == row.Rule
            && old.Value == row.Value
            && old.EvaluatorVersion == row.EvaluatorVersion
            && old.FiscalYear == row.FiscalYear
            && old.FiscalPeriod == row.FiscalPeriod
            && old.Form == row.Form
            && old.FiledDate == row.FiledDate
            && old.Frame == row.Frame
            && old.Source == row.Source
            && old.DocumentId == row.DocumentId
            && SameEvidence(old.Evidence, row.Evidence);
    }

    private static void Correct(FinancialFact fact, FiledShareRule rule, decimal corrected)
    {
        fact.Value = corrected;
        // The filed precision describes the count at its filed size; a sign leaves it alone.
        if (rule == FiledShareRule.CorrectedShareCount)
            fact.Decimals = null;
    }

    // A copy to judge, so that neither the caller's facts nor the stored ones change before the verdicts are written.
    private static FinancialFact At(FinancialFact fact, decimal value) =>
        new()
        {
            EquityIssuerId = fact.EquityIssuerId,
            FinancialConceptId = fact.FinancialConceptId,
            DocumentId = fact.DocumentId,
            Unit = fact.Unit,
            PeriodType = fact.PeriodType,
            PeriodStart = fact.PeriodStart,
            PeriodEnd = fact.PeriodEnd,
            Value = value,
            FiscalYear = fact.FiscalYear,
            FiscalPeriod = fact.FiscalPeriod,
            Form = fact.Form,
            FiledDate = fact.FiledDate,
            AccessionNumber = fact.AccessionNumber,
            Frame = fact.Frame,
            DimensionsKey = fact.DimensionsKey,
            Source = fact.Source,
        };

    private static async Task<Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)>> ConceptsRead(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var read = FiledShareFigures.ConceptsRead.ToHashSet();
        var tags = read.Select(concept => concept.Tag).Distinct().ToList();
        var rows = await dbContext
            .Set<FinancialConcept>()
            .AsNoTracking()
            .Where(concept => tags.Contains(concept.Tag))
            .Select(concept => new
            {
                concept.Id,
                concept.Taxonomy,
                concept.Tag,
            })
            .ToListAsync(cancellationToken);
        return rows.Where(row => read.Contains((row.Taxonomy, row.Tag)))
            .ToDictionary(row => row.Id, row => (row.Taxonomy, row.Tag));
    }

    private static FinancialFactRefusal Row(
        FiledShareVerdict verdict,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> concepts,
        DateTime now
    )
    {
        var fact = verdict.Fact;
        return new FinancialFactRefusal
        {
            EquityIssuerId = fact.EquityIssuerId,
            FinancialConceptId = fact.FinancialConceptId,
            DocumentId = fact.DocumentId,
            Unit = fact.Unit,
            PeriodType = fact.PeriodType,
            PeriodStart = fact.PeriodStart,
            PeriodEnd = fact.PeriodEnd,
            Value = verdict.Filed,
            FiscalYear = fact.FiscalYear,
            FiscalPeriod = fact.FiscalPeriod,
            Form = fact.Form,
            FiledDate = fact.FiledDate,
            AccessionNumber = fact.AccessionNumber,
            Frame = fact.Frame,
            DimensionsKey = fact.DimensionsKey,
            Source = fact.Source,
            Rule = verdict.Rule.ToString(),
            Evidence = JsonSerializer.Serialize(
                new
                {
                    verdict.Corrected,
                    verdict.Ratio,
                    verdict.SharesRead,
                    Profit = Describe(verdict.Profit),
                    Earnings = Describe(verdict.Earnings),
                    Shares = Describe(verdict.Shares),
                    Against = verdict.Witness == null
                        ? null
                        : new
                        {
                            Profit = Describe(verdict.Witness.Profit),
                            Earnings = Describe(verdict.Witness.Earnings),
                            Shares = Describe(verdict.Witness.Shares),
                        },
                },
                EvidenceJson
            ),
            EvaluatorVersion = FiledShareFigures.Version,
            RefusedAt = now,
        };

        object Describe(FinancialFact figure) =>
            figure == null
                ? null
                : new
                {
                    Accession = figure.AccessionNumber,
                    Start = figure.PeriodStart.ToString("yyyy-MM-dd"),
                    End = figure.PeriodEnd.ToString("yyyy-MM-dd"),
                    Filed = figure.FiledDate.ToString("yyyy-MM-dd"),
                    concepts[figure.FinancialConceptId].Tag,
                    figure.Unit,
                    figure.Value,
                };
    }

    private static decimal? Corrected(FinancialFactRefusal row)
    {
        using var evidence = JsonDocument.Parse(row.Evidence);
        return
            evidence.RootElement.TryGetProperty("corrected", out var value)
            && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal()
            : null;
    }

    // The column is jsonb, which returns the document respelled.
    private static bool SameEvidence(string recorded, string current)
    {
        using var left = JsonDocument.Parse(recorded);
        using var right = JsonDocument.Parse(current);
        return JsonElement.DeepEquals(left.RootElement, right.RootElement);
    }

    // One figure's stored fact and ledger rows beside what its verdict makes of them. `Filed` is null for a refusal whose
    // figure is no longer stated.
    private sealed record Change(
        FinancialFact Filed,
        FinancialFact Stored,
        IReadOnlyList<FinancialFactRefusal> Ledger,
        FiledShareVerdict Verdict,
        bool IsIncoming
    )
    {
        public decimal Value => Verdict?.Corrected ?? Filed.Value;
    }
}
