using System.Text.Json;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Judges an issuer's balance sheets as a whole, from every lane at once, before new facts are stored: the stored
/// consolidated balances of both sources, the facts refused earlier and the incoming ones. A fact the
/// <see cref="BalanceSheetEvaluator"/> refuses is deleted, recorded in <see cref="FinancialFactRefusal"/> and never
/// stored again while the evidence stands; a refusal later evidence lifts is withdrawn and its fact restored. The
/// verdict depends only on the facts, never on which lane or filing arrived first.
/// </summary>
[Service]
public class BalanceSheetRefusalGate
{
    // pg_advisory_lock's first key, naming this lock family; the second is the issuer's.
    private const int LockFamily = 1163282531;

    private static readonly JsonSerializerOptions EvidenceJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BalanceSheetRefusalGate> _logger;
    private readonly TimeProvider _timeProvider;

    public BalanceSheetRefusalGate(
        IServiceScopeFactory scopeFactory,
        ILogger<BalanceSheetRefusalGate> logger,
        TimeProvider timeProvider = null
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Holds the issuer's balance sheets until disposed, so two lanes never judge one issuer against each other's
    /// half-written facts. Hold it across the judgement and the caller's writes.
    /// </summary>
    public async Task<IAsyncDisposable> Hold(Guid issuerId, CancellationToken cancellationToken)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        try
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            await dbContext.Database.OpenConnectionAsync(cancellationToken);
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_lock({LockFamily}, hashtext({issuerId.ToString()}))",
                cancellationToken
            );
            return new Lease(scope, dbContext, issuerId);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Judges the issuer with <paramref name="incoming"/> about to be stored, and applies the verdict to what is
    /// stored and recorded. <paramref name="incomingWins"/> says whether an incoming fact replaces a stored one on
    /// the same key (Company Facts) or only fills a gap (filing-XBRL fills). Returns the verdict, which tells the
    /// caller which incoming facts not to store.
    /// </summary>
    public async Task<BalanceSheetGateVerdict> Judge(
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> incoming,
        bool incomingWins,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var concepts = await JudgedConcepts(dbContext, cancellationToken);
        var conceptIds = concepts.Keys.ToList();

        var stored = await dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == issuerId
                && fact.DimensionsKey == ""
                && fact.PeriodType == FactPeriodType.Instant
                && conceptIds.Contains(fact.FinancialConceptId)
            )
            .ToListAsync(cancellationToken);
        var recorded = await dbContext
            .Set<FinancialFactRefusal>()
            .Where(refusal => refusal.EquityIssuerId == issuerId)
            .ToListAsync(cancellationToken);

        // One candidate per natural key: what is stored or arriving outranks an earlier refusal of the same fact.
        var candidates = new Dictionary<FactKey, FinancialFact>();
        foreach (
            var refusal in recorded.Where(refusal =>
                concepts.ContainsKey(refusal.FinancialConceptId)
            )
        )
            candidates[FactKey.Of(refusal.ToFact())] = refusal.ToFact();
        foreach (var fact in stored)
            candidates[FactKey.Of(fact)] = fact;
        var storedKeys = stored.Select(FactKey.Of).ToHashSet();
        foreach (
            var fact in incoming.Where(fact =>
                fact.DimensionsKey == ""
                && fact.PeriodType == FactPeriodType.Instant
                && concepts.ContainsKey(fact.FinancialConceptId)
            )
        )
        {
            var key = FactKey.Of(fact);
            if (incomingWins || !storedKeys.Contains(key))
                candidates[key] = fact;
        }

        var facts = new Dictionary<BalanceSheetFigure, FinancialFact>();
        foreach (var fact in candidates.Values)
        {
            var (taxonomy, tag) = concepts[fact.FinancialConceptId];
            var figure = BalanceSheetFigure.From(fact, taxonomy, tag);
            if (figure != null)
                facts.TryAdd(figure, fact);
        }
        var judgement = BalanceSheetEvaluator.Evaluate(facts.Keys);
        var refused = judgement.Refused.ToDictionary(verdict => FactKey.Of(facts[verdict.Figure]));

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var incomingKeys = incoming.Select(FactKey.Of).ToHashSet();
        var recordedByKey = recorded.ToDictionary(refusal => FactKey.Of(refusal.ToFact()));

        dbContext.RemoveRange(stored.Where(fact => refused.ContainsKey(FactKey.Of(fact))));
        foreach (var (key, verdict) in refused)
        {
            var fact = facts[verdict.Figure];
            var evidence = Evidence(verdict);
            if (recordedByKey.TryGetValue(key, out var refusal))
            {
                if (refusal.Rule != verdict.Rule.ToString() || refusal.Evidence != evidence)
                    refusal.RefusedAt = now;
                Record(refusal, fact, verdict, evidence);
            }
            else
            {
                refusal = new FinancialFactRefusal { RefusedAt = now };
                Record(refusal, fact, verdict, evidence);
                dbContext.Add(refusal);
            }
        }
        // A refusal the evidence no longer bears is withdrawn. Its fact comes back unless its lane states it again
        // now, or Company Facts, the lane that stated it, no longer does.
        var lifted = recorded
            .Where(refusal => !refused.ContainsKey(FactKey.Of(refusal.ToFact())))
            .ToList();
        dbContext.RemoveRange(lifted);
        var restored = lifted
            .Where(refusal =>
                !storedKeys.Contains(FactKey.Of(refusal.ToFact()))
                && !incomingKeys.Contains(FactKey.Of(refusal.ToFact()))
                && !(incomingWins && refusal.Source == FinancialFactSource.CompanyFacts)
            )
            .Select(refusal => refusal.ToFact())
            .ToList();
        dbContext.AddRange(restored);

        var state = await dbContext
            .Set<BalanceSheetJudgementState>()
            .FirstOrDefaultAsync(row => row.EquityIssuerId == issuerId, cancellationToken);
        if (state == null)
        {
            state = new BalanceSheetJudgementState { EquityIssuerId = issuerId };
            dbContext.Add(state);
        }
        state.EvaluatorVersion = BalanceSheetEvaluator.Version;
        state.JudgedAt = now;
        await dbContext.SaveChangesAsync(cancellationToken);

        var newlyRefused = refused.Keys.Count(key => !recordedByKey.ContainsKey(key));
        if (newlyRefused > 0 || lifted.Count > 0)
            _logger.LogWarning(
                "Balance sheets of issuer {IssuerId}: refused {Refused} impossible facts, lifted {Lifted} earlier "
                    + "refusals, {Suspected} unproven suspicions left served",
                issuerId,
                newlyRefused,
                lifted.Count,
                judgement.Suspected.Count
            );
        return new BalanceSheetGateVerdict(refused.Keys.ToHashSet(), judgement.Suspected.Count);
    }

    /// <summary>Issuers whose stored filing-XBRL balance sheets an older evaluator version judged, or none has.</summary>
    public async Task<List<Guid>> IssuersDue(
        int limit,
        IReadOnlyCollection<Guid> excluded,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var current = dbContext
            .Set<BalanceSheetJudgementState>()
            .Where(state => state.EvaluatorVersion >= BalanceSheetEvaluator.Version)
            .Select(state => state.EquityIssuerId);
        return await dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.Source == FinancialFactSource.FilingXbrl
                && fact.DimensionsKey == ""
                && fact.PeriodType == FactPeriodType.Instant
                && !current.Contains(fact.EquityIssuerId)
                && !excluded.Contains(fact.EquityIssuerId)
            )
            .Select(fact => fact.EquityIssuerId)
            .Distinct()
            .OrderBy(issuerId => issuerId)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    private static async Task<Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)>> JudgedConcepts(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var tags = BalanceSheetEvaluator
            .ConceptsRead.Select(concept => concept.Tag)
            .Distinct()
            .ToList();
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
        return rows.Where(row => BalanceSheetEvaluator.Judges(row.Taxonomy, row.Tag))
            .ToDictionary(row => row.Id, row => (row.Taxonomy, row.Tag));
    }

    private static void Record(
        FinancialFactRefusal refusal,
        FinancialFact fact,
        BalanceSheetVerdict verdict,
        string evidence
    )
    {
        refusal.EquityIssuerId = fact.EquityIssuerId;
        refusal.FinancialConceptId = fact.FinancialConceptId;
        refusal.DocumentId = fact.DocumentId;
        refusal.Unit = fact.Unit;
        refusal.PeriodType = fact.PeriodType;
        refusal.PeriodStart = fact.PeriodStart;
        refusal.PeriodEnd = fact.PeriodEnd;
        refusal.Value = fact.Value;
        refusal.FiscalYear = fact.FiscalYear;
        refusal.FiscalPeriod = fact.FiscalPeriod;
        refusal.Form = fact.Form;
        refusal.FiledDate = fact.FiledDate;
        refusal.AccessionNumber = fact.AccessionNumber;
        refusal.Frame = fact.Frame;
        refusal.DimensionsKey = fact.DimensionsKey;
        refusal.Source = fact.Source;
        refusal.Rule = verdict.Rule.ToString();
        refusal.Evidence = evidence;
        refusal.EvaluatorVersion = BalanceSheetEvaluator.Version;
    }

    // The refused fact and every fact it was judged against, enough to judge it again by hand.
    private static string Evidence(BalanceSheetVerdict verdict) =>
        JsonSerializer.Serialize(
            new
            {
                Refused = Describe(verdict.Figure),
                Against = verdict.Evidence.Select(Describe).ToList(),
            },
            EvidenceJson
        );

    private static object Describe(BalanceSheetFigure figure) =>
        new
        {
            figure.Accession,
            Date = figure.Date.ToString("yyyy-MM-dd"),
            Taxonomy = figure.Taxonomy.ToString(),
            figure.Tag,
            figure.Unit,
            Source = figure.Source.ToString(),
            Form = figure.Form.Value,
            Filed = figure.Filed.ToString("yyyy-MM-dd"),
            figure.Value,
        };

    private sealed class Lease(
        AsyncServiceScope scope,
        EquiblesFinancialDbContext dbContext,
        Guid issuerId
    ) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_unlock({LockFamily}, hashtext({issuerId.ToString()}))"
                );
                await dbContext.Database.CloseConnectionAsync();
            }
            finally
            {
                await scope.DisposeAsync();
            }
        }
    }
}

/// <summary>The incoming and stored facts a judgement refused, and how many suspicions it left served.</summary>
public sealed record BalanceSheetGateVerdict(IReadOnlySet<FactKey> Refused, int Suspected)
{
    public bool Refuses(FinancialFact fact) => Refused.Contains(FactKey.Of(fact));
}

/// <summary>A fact's natural key, as the unique index states it.</summary>
public readonly record struct FactKey(
    Guid IssuerId,
    Guid ConceptId,
    string Unit,
    DateOnly Start,
    DateOnly End,
    string Accession,
    string DimensionsKey
)
{
    public static FactKey Of(FinancialFact fact) =>
        new(
            fact.EquityIssuerId,
            fact.FinancialConceptId,
            fact.Unit,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.AccessionNumber,
            fact.DimensionsKey
        );
}
