using System.Text.Json;
using System.Text.Json.Nodes;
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
/// withholds is not stored; either way <see cref="FinancialFactRefusal"/> keeps it as filed. Only the lines of
/// <see cref="FiledShareFigures.MayChange"/> are its to write, in the store and in the ledger alike: a US GAAP share
/// count is read and left alone.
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
        var changeable = concepts
            .Where(concept =>
                FiledShareFigures.MayChange(concept.Value.Taxonomy, concept.Value.Tag)
            )
            .Select(concept => concept.Key)
            .ToList();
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
                .Where(row =>
                    row.EquityIssuerId == issuerId
                    && Rules.Contains(row.Rule)
                    && changeable.Contains(row.FinancialConceptId)
                )
                .ToListAsync(cancellationToken)
        ).ToLookup(row => FactKey.Of(row.ToFact()));

        var fresh = incoming
            .Where(fact =>
                concepts.ContainsKey(fact.FinancialConceptId) && FiledShareFigures.Reads(fact)
            )
            .ToDictionary(FactKey.Of);
        var (asFiled, callers) = AsFiled(stored, ledger, fresh, replaces, isGone);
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
                    // What another report stored, or had withheld, is not an archived one's to change.
                    .Where(key => !onlyIncoming || callers.Contains(key))
                    .Select(key => new Change(
                        asFiled.GetValueOrDefault(key),
                        stored.GetValueOrDefault(key),
                        [.. ledger[key]],
                        verdicts.GetValueOrDefault(key),
                        IsCallers: callers.Contains(key)
                    )),
            ],
            concepts,
            cancellationToken
        );

        var kept = new List<FinancialFact>(incoming.Count);
        foreach (var fact in incoming)
        {
            // The precision an earlier read recorded, which Company Facts does not state.
            if (
                fact.Decimals == null
                && changeable.Contains(fact.FinancialConceptId)
                && asFiled.TryGetValue(FactKey.Of(fact), out var filed)
                && filed.Value == fact.Value
            )
                fact.Decimals = filed.Decimals;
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

    // Each figure once, at the value its filing tags: an import's over the stored or withheld one, either of those over a
    // fill, and for a figure the store holds corrected, the ledger's. The second set names the ones taken from the
    // caller, which it stores itself.
    private static (Dictionary<FactKey, FinancialFact> AsFiled, HashSet<FactKey> Callers) AsFiled(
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
            asFiled.Add(key, At(fact, FiledValue(key, fact)));
        }
        foreach (var rows in ledger.Where(rows => !stored.ContainsKey(rows.Key)))
        {
            // A corrected figure has a stored fact; without one something else removed it, and it stays removed.
            var withheld = rows.FirstOrDefault(row => Corrected(row) == null)?.ToFact();
            if (
                withheld != null
                && !(fresh.ContainsKey(rows.Key) ? replaces(withheld) : isGone(withheld))
            )
                asFiled.Add(rows.Key, withheld);
        }
        var callers = fresh.Keys.Where(key => !asFiled.ContainsKey(key)).ToHashSet();
        foreach (var key in callers)
            asFiled.Add(key, At(fresh[key], fresh[key].Value));
        foreach (var (key, fact) in asFiled)
            fact.Decimals = ReportedDecimals(key, fact.Value);
        return (asFiled, callers);

        decimal FiledValue(FactKey key, FinancialFact fact) =>
            ledger[key].FirstOrDefault(row => Corrected(row) == fact.Value)?.Value ?? fact.Value;

        // The filing's own statement of its precision, from whichever holds it: Company Facts states none, and neither
        // does a stored fact whose value was replaced.
        int? ReportedDecimals(FactKey key, decimal value) =>
            (fresh.TryGetValue(key, out var read) && read.Value == value ? read.Decimals : null)
            ?? (
                stored.TryGetValue(key, out var fact) && FiledValue(key, fact) == value
                    ? fact.Decimals
                    : null
            )
            ?? ledger[key].Where(row => row.Value == value).Select(Decimals).FirstOrDefault();
    }

    /// <summary>
    /// Gives a filing's reported precision to its figures the ledger keeps as filed, which
    /// <paramref name="reported"/> names with their filed values. The stored facts hold a corrected value or none, so the
    /// extraction that matches them by value never reaches these. The issuer's next judgement reads it.
    /// </summary>
    internal async Task TakePrecision(
        Guid issuerId,
        string accession,
        IReadOnlyDictionary<
            (FactTaxonomy Taxonomy, string Tag, string Unit, DateOnly Start, DateOnly End),
            (decimal Value, int? Decimals)
        > reported,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var rows = await dbContext
            .Set<FinancialFactRefusal>()
            .Include(row => row.FinancialConcept)
            .Where(row =>
                row.EquityIssuerId == issuerId
                && row.AccessionNumber == accession
                && row.DimensionsKey == ""
                && Rules.Contains(row.Rule)
            )
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var concept = row.FinancialConcept;
            if (
                !FiledShareFigures.MayChange(concept.Taxonomy, concept.Tag)
                || !reported.TryGetValue(
                    (concept.Taxonomy, concept.Tag, row.Unit, row.PeriodStart, row.PeriodEnd),
                    out var filed
                )
                || filed.Value != row.Value
                || filed.Decimals is not { } decimals
                || Decimals(row) == decimals
            )
                continue;
            var evidence = JsonNode.Parse(row.Evidence).AsObject();
            evidence["decimals"] = decimals;
            row.Evidence = evidence.ToJsonString();
        }
        await dbContext.SaveChangesAsync(cancellationToken);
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
            else if (
                change.Filed != null
                && (stored.Value != change.Value || stored.Decimals != change.Decimals)
            )
            {
                var value = change.Value;
                var decimals = change.Decimals;
                await fact.ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(row => row.Value, value)
                            .SetProperty(row => row.Decimals, decimals),
                    cancellationToken
                );
            }
            return;
        }
        // Withheld until now, and right as filed or proven at another value, with no fact of the caller's to store.
        if (
            change is { Filed: { } withheld, IsCallers: false }
            && change.Verdict is null or { Corrected: not null }
        )
        {
            var filed = At(withheld, change.Value);
            filed.Decimals = change.Decimals;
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
                ? change.IsCallers || change.Verdict.Corrected == null
                : change.Verdict.Corrected == change.Stored.Value
                    && change.Decimals == change.Stored.Decimals;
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
            Decimals = fact.Decimals,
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
                    fact.Decimals,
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

    private static decimal? Corrected(FinancialFactRefusal row) => Number(row, "corrected");

    /// <summary>The value a figure of this ledger row is stored at, or null for one withheld or of another gate.</summary>
    internal static decimal? CorrectedValue(FinancialFactRefusal row) =>
        Rules.Contains(row.Rule) ? Corrected(row) : null;

    private static int? Decimals(FinancialFactRefusal row) => (int?)Number(row, "decimals");

    private static decimal? Number(FinancialFactRefusal row, string name)
    {
        using var evidence = JsonDocument.Parse(row.Evidence);
        return
            evidence.RootElement.TryGetProperty(name, out var value)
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
        bool IsCallers
    )
    {
        public decimal Value => Verdict?.Corrected ?? Filed.Value;

        // The filed precision describes the count at its filed size; a sign leaves it alone.
        public int? Decimals =>
            Verdict?.Rule == FiledShareRule.CorrectedShareCount ? null : Filed.Decimals;
    }
}
