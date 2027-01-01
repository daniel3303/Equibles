using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Judges an issuer's balance sheets as a whole, from every lane at once, before new facts are stored: the stored
/// consolidated balances of Company Facts and filing XBRL, the facts refused earlier and the incoming ones. A fact the
/// <see cref="BalanceSheetEvaluator"/> or the import's vote refuses is deleted, recorded in
/// <see cref="FinancialFactRefusal"/> and never stored again while the evidence stands; a refusal later evidence lifts
/// is withdrawn and its fact restored.
/// </summary>
/// <remarks>
/// Only a Company Facts import holds every raw figure: what its filter drops (a proxy's restatement, an outvoted
/// filing) is stored nowhere else. So the import alone counts the vote, and a fill that could change a verdict sends
/// the issuer back through it (<see cref="JudgeFills"/>). The survivors then never depend on which lane landed first.
/// </remarks>
[Service]
public class BalanceSheetRefusalGate
{
    // pg_advisory_lock's first key, naming this lock family; the second is the issuer's.
    private const int LockFamily = 1163282531;

    // The lanes that bring a deleted fact back, the import by restating it and the fill lane from the ledger. A fact
    // of any other source is neither judged nor evidence: nothing would ever restore it.
    internal static readonly FinancialFactSource[] JudgedSources =
    [
        FinancialFactSource.CompanyFacts,
        FinancialFactSource.FilingXbrl,
    ];

    // The ledger is shared with rules this gate does not evaluate, whose rows it must neither lift nor restore.
    private static readonly string[] OwnRules = Enum.GetNames<BalanceSheetRule>();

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

    // Publication uses independent transactions. Hold both locks on a separate connection
    // through the last write. FOR SHARE blocks corrections but allows the facts' foreign keys.
    internal async Task<IAsyncDisposable> HoldEsef(
        Document document,
        EquiblesFinancialDbContext trackingContext,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var source = (NpgsqlConnection)db.Database.GetDbConnection();
        var connection = (NpgsqlConnection)((ICloneable)source).Clone();
        try
        {
            await connection.OpenAsync(cancellationToken);
            var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT pg_advisory_xact_lock(@family, hashtext(@issuer));
                SELECT "Id" FROM "Document" WHERE "Id" = @id FOR SHARE
                """;
            command.Parameters.AddWithValue("family", LockFamily);
            command.Parameters.AddWithValue("issuer", document.EquityIssuerId.ToString());
            command.Parameters.AddWithValue("id", document.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
            if (
                !await EsefExtractionAttempt
                    .Unchanged(db, document, trackingContext)
                    .AnyAsync(cancellationToken)
            )
                throw new DbUpdateConcurrencyException(
                    "European report changed during extraction."
                );
            // The connection owns the read-only transaction. Closing it releases both locks.
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Judges a Company Facts import: the evaluator on the complete raw figures and the issuer's fills, then the
    /// quality filter, whose vote leaves out what the evaluator refused. Records both refusals and returns the
    /// filter's result, whose accepted facts are the caller's to store and rejected ones to delete.
    /// </summary>
    internal async Task<FinancialFactImportQualityFilter.FilterResult> JudgeCompanyFacts(
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds,
        CancellationToken cancellationToken,
        bool recordDecisions = true
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var known = await Load(dbContext, issuerId, cancellationToken);

        // Company Facts states a filing's figures anew on every import, and stands in for a 10-Q or 10-K fill from the
        // moment it carries the accession. What it leaves out only the store or the ledger holds: the other fills,
        // some labelled Company Facts because they were stored before facts carried a source.
        var emitted = facts.Select(fact => fact.AccessionNumber).ToHashSet();
        bool IsLeftOut(FinancialFact fact) =>
            !emitted.Contains(fact.AccessionNumber)
            || (
                fact.Source == FinancialFactSource.FilingXbrl
                && !XbrlFactExtractionService.DomesticPeriodicForms.Contains(fact.Form)
            );
        var refusedBefore = known
            .Recorded.Select(refusal => refusal.ToFact())
            .Where(IsLeftOut)
            .DistinctBy(FactKey.Of)
            .ToList();
        var (quality, refused, suspected) = JudgeImport(
            facts,
            conceptIds,
            known.Concepts,
            refusedBefore.Concat(
                known.Stored.Where(fact =>
                    fact.Source == FinancialFactSource.CompanyFacts || IsLeftOut(fact)
                )
            )
        );

        // Repairing a form needs the same verdict without deleting or restoring
        // any figures or advancing the judgement checkpoint.
        if (!recordDecisions)
            return quality;

        // A period ending after its filing is never stored, so its refusal could restore nothing.
        var refusals = refused
            .Values.Where(refusal => refusal.Fact.PeriodEnd <= refusal.Fact.FiledDate)
            .Concat(
                Outvoted(quality, known.Concepts, conceptIds)
                    .Where(refusal => refusal.Fact.PeriodEnd <= refusal.Fact.FiledDate)
            )
            // A filing no longer stated has no vote to count again.
            .Concat(
                known
                    .Recorded.Where(row => IsVote(row) && !emitted.Contains(row.AccessionNumber))
                    .Select(Standing)
            )
            .ToList();
        var stated = facts.Select(FactKey.Of).ToHashSet();
        await Apply(
            dbContext,
            issuerId,
            known,
            refusals,
            suspected,
            refusedBefore.Where(fact => !stated.Contains(FactKey.Of(fact))),
            reopenCompanyFacts: false,
            cancellationToken
        );
        return quality;
    }

    // What an import of these facts refuses beside the issuer's other facts: the evaluator's refusals, then the quality
    // filter's without them. Pure, and called by tests/Equibles.FinancialFactsReplay by name, so a pull request's replay
    // measures the import as it works.
    internal static ImportJudgement JudgeImport(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> concepts,
        IEnumerable<FinancialFact> others
    )
    {
        var read = BalanceSheetEvaluator.ConceptsRead.ToHashSet();
        var balances = concepts
            .Where(concept => read.Contains(concept.Value))
            .ToDictionary(concept => concept.Key, concept => concept.Value);
        var (refused, suspected) = Evaluate(
            balances,
            others,
            FinancialFactsImportService.CollapseToNaturalKey(
                facts
                    .Where(fact => IsBalance(fact) && balances.ContainsKey(fact.FinancialConceptId))
                    .ToList()
            )
        );
        return new ImportJudgement(
            FinancialFactImportQualityFilter.Apply(facts, conceptIds, refused.Keys.ToHashSet()),
            refused,
            suspected
        );
    }

    /// <summary>
    /// Judges the issuer's stored balances with <paramref name="fills"/> about to be stored, which fill gaps and
    /// replace nothing. Returns what to keep out of the store. When the fills are new evidence about an issuer with any
    /// refusal or suspicion, its next Company Facts import is a full replay, which counts the vote again and judges
    /// them beside the raw figures only that import sees.
    /// </summary>
    public async Task<BalanceSheetGateVerdict> JudgeFills(
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> fills,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var known = await Load(dbContext, issuerId, cancellationToken);
        var incoming = fills
            .Where(fact => IsBalance(fact) && known.Concepts.ContainsKey(fact.FinancialConceptId))
            .ToList();
        var refusedBefore = known
            .Recorded.Select(refusal => refusal.ToFact())
            .DistinctBy(FactKey.Of)
            .ToList();
        var judgement = Evaluate(
            known.Concepts,
            refusedBefore.Where(fact => fact.Source == FinancialFactSource.FilingXbrl),
            incoming,
            refusedBefore.Where(fact => fact.Source == FinancialFactSource.CompanyFacts),
            known.Stored
        );

        var votes = known.Recorded.Where(IsVote).ToList();
        var incomingKeys = incoming.Select(FactKey.Of).ToHashSet();
        var lifted = refusedBefore.Where(fact =>
            fact.Source == FinancialFactSource.CompanyFacts
            || !incomingKeys.Contains(FactKey.Of(fact))
        );

        var earlier = known
            .Stored.Concat(refusedBefore)
            .GroupBy(FactKey.Of)
            .ToDictionary(fact => fact.Key, fact => fact.First().Value);
        var inDoubt =
            known.Recorded.Count > 0
            || known.State?.Suspected > 0
            || judgement.Refused.Count > 0
            || judgement.Suspected > 0;
        var isNewEvidence = incoming.Any(fact =>
            !earlier.TryGetValue(FactKey.Of(fact), out var value) || value != fact.Value
        );

        await Apply(
            dbContext,
            issuerId,
            known,
            [.. judgement.Refused.Values, .. votes.Select(Standing)],
            judgement.Suspected,
            lifted,
            reopenCompanyFacts: inDoubt && isNewEvidence,
            cancellationToken
        );
        return new BalanceSheetGateVerdict(
            judgement
                .Refused.Keys.Concat(votes.Select(vote => FactKey.Of(vote.ToFact())))
                .ToHashSet(),
            judgement.Suspected
        );
    }

    /// <summary>
    /// Which of an archived report's <paramref name="fills"/> the evaluator refuses beside the issuer's other balances.
    /// It only reads: nothing stored is deleted, no refusal is recorded and no import is sent back.
    /// </summary>
    internal async Task<IReadOnlySet<FactKey>> RefusedOfArchived(
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> fills,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var known = await Load(dbContext, issuerId, cancellationToken, includeArchived: true);
        var refusedBefore = known.Recorded.Select(refusal => refusal.ToFact()).ToList();
        var (refused, _) = Evaluate(known.Concepts, refusedBefore, known.Stored, fills);
        return refused.Keys.Concat(refusedBefore.Select(FactKey.Of)).ToHashSet();
    }

    // An import under way has judged without these fills: clearing its attempt keeps it from recording itself as
    // complete, so the replay still runs once its cooldown ends. One statement on the row as it stands, so an attempt
    // claimed at any moment before it is cleared too.
    private static Task<int> ReopenCompanyFacts(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Set<FinancialFactsSyncStatus>()
            .Where(row => row.EquityIssuerId == issuerId)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(row => row.ImporterVersion, 0)
                        .SetProperty(row => row.ImportAttemptId, (Guid?)null),
                cancellationToken
            );

    private sealed record Known(
        Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> Concepts,
        List<FinancialFact> Stored,
        List<FinancialFactRefusal> Recorded,
        BalanceSheetJudgementState State
    );

    internal sealed record Refusal(FinancialFact Fact, BalanceSheetRule Rule, string Evidence);

    internal sealed record ImportJudgement(
        FinancialFactImportQualityFilter.FilterResult Quality,
        Dictionary<FactKey, Refusal> Refused,
        int Suspected
    );

    private static bool IsBalance(FinancialFact fact) =>
        fact.DimensionsKey == string.Empty && fact.PeriodType == FactPeriodType.Instant;

    private static bool IsVote(FinancialFactRefusal refusal) =>
        refusal.Rule == nameof(BalanceSheetRule.OutvotedByOtherFilings);

    private static Refusal Standing(FinancialFactRefusal vote) =>
        new(vote.ToFact(), BalanceSheetRule.OutvotedByOtherFilings, vote.Evidence);

    private static async Task<Known> Load(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        CancellationToken cancellationToken,
        bool includeArchived = false
    )
    {
        var concepts = await ConceptsRead(dbContext, cancellationToken);
        var conceptIds = concepts.Keys.ToList();
        var balances = includeArchived
            ? dbContext.Set<FinancialFact>()
            : WithoutArchived(dbContext);
        return new Known(
            concepts,
            await balances
                .Where(fact =>
                    fact.EquityIssuerId == issuerId
                    && fact.DimensionsKey == ""
                    && fact.PeriodType == FactPeriodType.Instant
                    && conceptIds.Contains(fact.FinancialConceptId)
                    && JudgedSources.Contains(fact.Source)
                )
                .ToListAsync(cancellationToken),
            await dbContext
                .Set<FinancialFactRefusal>()
                .Where(refusal =>
                    refusal.EquityIssuerId == issuerId
                    && OwnRules.Contains(refusal.Rule)
                    && JudgedSources.Contains(refusal.Source)
                )
                .ToListAsync(cancellationToken),
            await dbContext
                .Set<BalanceSheetJudgementState>()
                .FirstOrDefaultAsync(row => row.EquityIssuerId == issuerId, cancellationToken)
        );
    }

    // What an archived report stated is no evidence here, or reading an archive could delete a live figure.
    private static IQueryable<FinancialFact> WithoutArchived(
        EquiblesFinancialDbContext dbContext
    ) =>
        dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.Source != FinancialFactSource.FilingXbrl
                || !dbContext
                    .Set<SecArchiveDocument>()
                    .Any(archived => archived.DocumentId == fact.DocumentId)
            );

    // One candidate per natural key: a later source outranks an earlier one stating the same fact.
    private static (Dictionary<FactKey, Refusal> Refused, int Suspected) Evaluate(
        Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> concepts,
        params IEnumerable<FinancialFact>[] sources
    )
    {
        var candidates = new Dictionary<FactKey, FinancialFact>();
        foreach (
            var fact in sources
                .SelectMany(source => source)
                .Where(fact => IsBalance(fact) && concepts.ContainsKey(fact.FinancialConceptId))
        )
            candidates[FactKey.Of(fact)] = fact;

        var facts = new Dictionary<BalanceSheetFigure, FinancialFact>();
        foreach (var fact in candidates.Values)
        {
            var (taxonomy, tag) = concepts[fact.FinancialConceptId];
            facts.TryAdd(BalanceSheetFigure.From(fact, taxonomy, tag), fact);
        }
        var judgement = BalanceSheetEvaluator.Evaluate(facts.Keys);
        return (
            judgement.Refused.ToDictionary(
                verdict => FactKey.Of(facts[verdict.Figure]),
                verdict => new Refusal(facts[verdict.Figure], verdict.Rule, Evidence(verdict))
            ),
            judgement.Suspected.Count
        );
    }

    // The balances the import's vote refused. The vote also refuses facts of other statements, which no ledger keeps.
    private static IEnumerable<Refusal> Outvoted(
        FinancialFactImportQualityFilter.FilterResult quality,
        Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> concepts,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds
    )
    {
        var balances = quality
            .Outvoted.Keys.Where(fact =>
                IsBalance(fact)
                && concepts.TryGetValue(fact.FinancialConceptId, out var concept)
                && BalanceSheetEvaluator.Judges(concept.Taxonomy, concept.Tag)
            )
            .ToList();
        if (balances.Count == 0)
            return [];
        var names = conceptIds.ToDictionary(concept => concept.Value, concept => concept.Key);
        return FinancialFactsImportService
            .CollapseToNaturalKey(balances)
            .Select(fact => new Refusal(
                fact,
                BalanceSheetRule.OutvotedByOtherFilings,
                Evidence(fact, quality.Outvoted[fact], names)
            ));
    }

    // Brings the store and the ledger to the refusals reached. Each reason is a row of its own, so a figure refused
    // twice comes back only when both are gone. Facts of withdrawn refusals are restored from restorable alone.
    private async Task Apply(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        Known known,
        IReadOnlyCollection<Refusal> refusals,
        int suspected,
        IEnumerable<FinancialFact> restorable,
        bool reopenCompanyFacts,
        CancellationToken cancellationToken
    )
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var refusedKeys = refusals.Select(refusal => FactKey.Of(refusal.Fact)).ToHashSet();
        var recorded = known.Recorded.ToDictionary(row =>
            (Key: FactKey.Of(row.ToFact()), row.Rule)
        );
        var newRows = new List<FinancialFactRefusal>();
        var existingKeys = new HashSet<FactKey>();
        foreach (var refusal in refusals)
        {
            var key = (FactKey.Of(refusal.Fact), refusal.Rule.ToString());
            if (!recorded.Remove(key, out var row))
            {
                row = new FinancialFactRefusal { RefusedAt = now };
                newRows.Add(row);
            }
            else
            {
                existingKeys.Add(key.Item1);
                if (!SameEvidence(row.Evidence, refusal.Evidence))
                    row.RefusedAt = now;
            }
            Record(row, refusal);
        }
        var lifted = recorded.Count;
        dbContext.RemoveRange(recorded.Values);
        await Restore(
            dbContext,
            issuerId,
            restorable.Where(fact => !refusedKeys.Contains(FactKey.Of(fact))).ToList(),
            cancellationToken
        );

        var state = known.State;
        if (state == null)
        {
            state = new BalanceSheetJudgementState { EquityIssuerId = issuerId };
            dbContext.Add(state);
        }
        state.EvaluatorVersion = BalanceSheetEvaluator.Version;
        state.Suspected = suspected;
        state.JudgedAt = now;
        var added = await dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                var accepted = new HashSet<FactKey>(existingKeys);
                var inserted = 0;
                if (newRows.Count > 0)
                {
                    var written = await FinancialFactStorage
                        .InsertRefusals(dbContext, newRows)
                        .RunAndReturnAsync(cancellationToken);
                    inserted = written.Count;
                    accepted.UnionWith(written.Select(row => FactKey.Of(row.ToFact())));
                }
                dbContext.RemoveRange(
                    known.Stored.Where(fact => accepted.Contains(FactKey.Of(fact)))
                );
                await dbContext.SaveChangesAsync(
                    acceptAllChangesOnSuccess: false,
                    cancellationToken
                );
                if (reopenCompanyFacts)
                    await ReopenCompanyFacts(dbContext, issuerId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return inserted;
            });
        dbContext.ChangeTracker.AcceptAllChanges();

        if (added > 0 || lifted > 0)
            _logger.LogWarning(
                "Balance sheets of issuer {IssuerId}: recorded {Refused} refusals, lifted {Lifted} earlier ones, "
                    + "{Suspected} unproven suspicions left served",
                issuerId,
                added,
                lifted,
                suspected
            );
    }

    // Adds back the facts whose key no stored fact holds, of any source: the unique index does not tell sources apart.
    // A document deleted since the refusal is no longer a link the fact can keep.
    private static async Task Restore(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> facts,
        CancellationToken cancellationToken
    )
    {
        if (facts.Count == 0)
            return;
        var conceptIds = facts.Select(fact => fact.FinancialConceptId).Distinct().ToList();
        var accessions = facts.Select(fact => fact.AccessionNumber).Distinct().ToList();
        var taken = (
            await dbContext
                .Set<FinancialFact>()
                .AsNoTracking()
                .Where(fact =>
                    fact.EquityIssuerId == issuerId
                    && fact.DimensionsKey == ""
                    && conceptIds.Contains(fact.FinancialConceptId)
                    && accessions.Contains(fact.AccessionNumber)
                )
                .ToListAsync(cancellationToken)
        )
            .Select(FactKey.Of)
            .ToHashSet();
        var linked = facts
            .Where(fact => fact.DocumentId != null)
            .Select(fact => fact.DocumentId.Value)
            .Distinct()
            .ToList();
        var documents = await dbContext
            .Set<Document>()
            .Where(document => linked.Contains(document.Id))
            .Select(document => document.Id)
            .ToHashSetAsync(cancellationToken);
        foreach (var fact in facts.Where(fact => !taken.Contains(FactKey.Of(fact))))
        {
            if (fact.DocumentId is { } documentId && !documents.Contains(documentId))
                fact.DocumentId = null;
            dbContext.Add(fact);
        }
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
        var facts = WithoutArchived(dbContext);
        // From the issuers, probing each one's fills, so the hourly check reads no fill when nobody is due.
        return await dbContext
            .Set<EquityIssuer>()
            .Where(issuer =>
                !current.Contains(issuer.Id)
                && !excluded.Contains(issuer.Id)
                && facts.Any(fact =>
                    fact.EquityIssuerId == issuer.Id
                    && fact.Source == FinancialFactSource.FilingXbrl
                    && fact.DimensionsKey == ""
                    && fact.PeriodType == FactPeriodType.Instant
                )
            )
            .OrderBy(issuer => issuer.Id)
            .Select(issuer => issuer.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    private static async Task<Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)>> ConceptsRead(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var read = BalanceSheetEvaluator.ConceptsRead.ToHashSet();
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

    private static void Record(FinancialFactRefusal row, Refusal refusal)
    {
        var fact = refusal.Fact;
        row.EquityIssuerId = fact.EquityIssuerId;
        row.FinancialConceptId = fact.FinancialConceptId;
        row.DocumentId = fact.DocumentId;
        row.Unit = fact.Unit;
        row.PeriodType = fact.PeriodType;
        row.PeriodStart = fact.PeriodStart;
        row.PeriodEnd = fact.PeriodEnd;
        row.Value = fact.Value;
        row.FiscalYear = fact.FiscalYear;
        row.FiscalPeriod = fact.FiscalPeriod;
        row.Form = fact.Form;
        row.FiledDate = fact.FiledDate;
        row.AccessionNumber = fact.AccessionNumber;
        row.Frame = fact.Frame;
        row.DimensionsKey = fact.DimensionsKey;
        row.Source = fact.Source;
        row.Rule = refusal.Rule.ToString();
        if (!SameEvidence(row.Evidence, refusal.Evidence))
            row.Evidence = refusal.Evidence;
        row.EvaluatorVersion = BalanceSheetEvaluator.Version;
    }

    // The column is jsonb, which returns the document respelled.
    private static bool SameEvidence(string recorded, string current)
    {
        if (recorded == null)
            return false;
        using var left = JsonDocument.Parse(recorded);
        using var right = JsonDocument.Parse(current);
        return JsonElement.DeepEquals(left.RootElement, right.RootElement);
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

    // The refused fact, the dates its filing lost and by how many filings, and the first filings of each majority.
    private static string Evidence(
        FinancialFact refused,
        FinancialFactImportQualityFilter.Outvote vote,
        Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> names
    )
    {
        object Figure(FinancialFact fact)
        {
            var (taxonomy, tag) = names[fact.FinancialConceptId];
            return Describe(
                new BalanceSheetFigure(
                    taxonomy,
                    tag,
                    fact.Unit,
                    fact.PeriodEnd,
                    fact.AccessionNumber,
                    fact.Form,
                    fact.FiledDate,
                    fact.Source,
                    fact.Value
                )
            );
        }
        return JsonSerializer.Serialize(
            new
            {
                Refused = Figure(refused),
                Against = vote
                    .Periods.SelectMany(period => period.Witnesses)
                    .Distinct()
                    .Select(Figure)
                    .ToList(),
                Votes = vote
                    .Periods.Select(period => new
                    {
                        Stated = Figure(period.Fact),
                        period.StatedBy,
                        period.OutvotedBy,
                    })
                    .ToList(),
            },
            EvidenceJson
        );
    }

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
