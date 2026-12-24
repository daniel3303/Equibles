using System.Text.Json;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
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
/// Applies <see cref="PerShareScale"/> to a European report's consolidated per-share fills. A figure whose filed scale
/// is proven wrong is stored without it; one nothing settles is kept out of the store. Both leave the figure as filed
/// in <see cref="FinancialFactRefusal"/>, which is what a later filing lifts and what an xBRL-JSON copy of the same
/// report, which states no scale, is corrected from.
/// </summary>
/// <remarks>
/// Run it while the issuer is held (<see cref="BalanceSheetRefusalGate.Hold"/>), so two reports of one issuer never
/// judge each other half written. Stored rows are found by accession and European form, never by
/// <see cref="FinancialFact.Source"/>: rows stored before facts carried a source are labelled Company Facts.
/// </remarks>
[Service]
public class PerShareScaleGate
{
    private static readonly string[] Rules = Enum.GetNames<PerShareScaleRule>();

    private static readonly JsonSerializerOptions EvidenceJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PerShareScaleGate> _logger;
    private readonly TimeProvider _timeProvider;

    public PerShareScaleGate(
        IServiceScopeFactory scopeFactory,
        ILogger<PerShareScaleGate> logger,
        TimeProvider timeProvider = null
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Judges the document's fills before they are stored and returns the ones to store. Rows an earlier read stored
    /// as filed are corrected or removed here, because a fill never overwrites a stored value.
    /// </summary>
    internal async Task<List<FinancialFact>> JudgeFills(
        Document document,
        IReadOnlyCollection<ParsedXbrlFact> filing,
        IReadOnlyList<(FinancialFact Fact, ParsedXbrlFact Filed)> fills,
        CancellationToken cancellationToken
    )
    {
        var facts = fills.Select(fill => fill.Fact).ToList();
        if (document.DocumentType?.IsEsef() != true)
            return facts;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        await CorrectEarlierReads(dbContext, fills, cancellationToken);
        var issuerId = document.EquityIssuerId;
        var judged = fills.Where(fill => PerShareScale.Judges(fill.Filed)).ToList();
        // A figure without a fault of its own can still be filed in pence or cents.
        var candidates = judged.Where(fill => fill.Fact.Value != 0).ToList();
        var recorded = await Recorded(dbContext, issuerId, cancellationToken);
        if (candidates.Count == 0 && recorded.Count == 0)
            return facts;

        var refusals = new List<Refusal>();
        if (candidates.Count > 0)
        {
            var evidence = await LoadEvidence(
                dbContext,
                issuerId,
                candidates.Select(fill => fill.Fact.FinancialConceptId).Distinct().ToList(),
                cancellationToken
            );
            var byCandidate = candidates.ToDictionary<
                (FinancialFact Fact, ParsedXbrlFact Filed),
                PerShareScaleCandidate,
                (FinancialFact Fact, ParsedXbrlFact Filed)
            >(
                fill => new PerShareScaleCandidate(
                    PerShareScale.Fault(fill.Filed) ?? PerShareScaleFault.MinorUnit,
                    fill.Filed.Tag,
                    fill.Fact.Unit,
                    fill.Fact.PeriodStart,
                    fill.Fact.PeriodEnd,
                    fill.Fact.Value,
                    PerShareScale.SuspectScale(fill.Filed),
                    fill.Fact.FiledDate,
                    PerShareScale.WeightedShareCount(
                        fill.Filed.Tag,
                        fill.Fact.PeriodStart,
                        fill.Fact.PeriodEnd,
                        filing
                    ),
                    PerShareScale.OwnProduct(fill.Filed, filing),
                    evidence.Witnesses(fill.Fact, fill.Filed.Tag),
                    fill.Filed.PrintedUnit
                ),
                fill => fill,
                ReferenceEqualityComparer.Instance
            );
            foreach (var verdict in PerShareScale.Judge(byCandidate.Keys, evidence.SplitDates))
            {
                if (verdict.Proof == PerShareScaleProof.LeftAsFiled)
                    continue;
                var (fact, filed) = byCandidate[verdict.Candidate];
                refusals.Add(Refusal.Of(fact, verdict, filed.EarlierReadValue));
            }
        }
        if (document.XbrlType == XbrlType.JsonXbrl)
            refusals.AddRange(
                await FollowInlineCopy(dbContext, document, judged, recorded, cancellationToken)
            );

        await Write(
            dbContext,
            refusals,
            recorded.Where(row => row.AccessionNumber == document.AccessionNumber).ToList(),
            cancellationToken
        );
        if (refusals.Count == 0)
            return facts;

        _logger.LogWarning(
            "Per-share figures of document {DocumentId} ({Accession}) filed too large: "
                + "{Corrected} corrected, {Withheld} withheld for want of proof.",
            document.Id,
            document.AccessionNumber,
            refusals.Count(refusal => refusal.Corrected != null),
            refusals.Count(refusal => refusal.Corrected == null)
        );
        var refused = refusals.ToDictionary(refusal => refusal.Key);
        var kept = new List<FinancialFact>();
        foreach (var fact in facts)
        {
            if (refused.TryGetValue(Slot.Of(fact), out var refusal))
            {
                if (refusal.Corrected is not { } corrected)
                    continue;
                fact.Value = corrected;
                // The filed precision describes the scaled figure.
                fact.Decimals = null;
            }
            kept.Add(fact);
        }
        return kept;
    }

    /// <summary>
    /// Judges the issuer's withheld figures again once the document's facts are stored: this filing may state one
    /// without the scale. A figure so proven is stored, and an xBRL-JSON copy of a corrected report follows it.
    /// </summary>
    internal async Task LiftProven(Document document, CancellationToken cancellationToken)
    {
        if (document.DocumentType?.IsEsef() != true)
            return;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var issuerId = document.EquityIssuerId;
        var lifted = 0;
        while (true)
        {
            var withheld = (await Recorded(dbContext, issuerId, cancellationToken))
                .Where(row => row.Rule == nameof(PerShareScaleRule.UnprovenPerShareScale))
                .ToList();
            if (withheld.Count == 0)
                break;
            var evidence = await LoadEvidence(
                dbContext,
                issuerId,
                withheld.Select(row => row.FinancialConceptId).Distinct().ToList(),
                cancellationToken
            );
            var refusals = new List<Refusal>();
            foreach (var filing in withheld.GroupBy(row => row.AccessionNumber))
            {
                var rows = filing.ToDictionary<
                    FinancialFactRefusal,
                    PerShareScaleCandidate,
                    FinancialFactRefusal
                >(
                    row =>
                    {
                        var tag = evidence.Tags[row.FinancialConceptId];
                        var fact = row.ToFact();
                        return new PerShareScaleCandidate(
                            Enum.Parse<PerShareScaleFault>(Text(row, "fault")),
                            tag,
                            row.Unit,
                            row.PeriodStart,
                            row.PeriodEnd,
                            row.Value,
                            Scale(row),
                            row.FiledDate,
                            evidence.WeightedShares(tag, fact, row.AccessionNumber),
                            // The filing's own product was silent when the figure was withheld.
                            PerShareScaleProduct.Silent,
                            evidence.Witnesses(fact, tag)
                        );
                    },
                    row => row,
                    ReferenceEqualityComparer.Instance
                );
                refusals.AddRange(
                    PerShareScale
                        .Judge(rows.Keys, evidence.SplitDates)
                        .Where(verdict => verdict.IsCorrected)
                        .Select(verdict =>
                            Refusal.Of(
                                rows[verdict.Candidate].ToFact(),
                                verdict,
                                Number(rows[verdict.Candidate], "earlierRead")
                            )
                        )
                );
            }
            if (refusals.Count == 0)
                break;
            var keys = refusals.Select(refusal => refusal.Key).ToHashSet();
            await Write(
                dbContext,
                refusals,
                withheld.Where(row => keys.Contains(Slot.Of(row.ToFact()))).ToList(),
                cancellationToken,
                restore: true
            );
            lifted += refusals.Count;
        }
        await CorrectJsonCopies(dbContext, issuerId, cancellationToken);
        await SendBackMinorUnits(dbContext, document, cancellationToken);
        if (lifted > 0)
            _logger.LogInformation(
                "Per-share figures of issuer {IssuerId}: {Lifted} withheld ones proven by document {DocumentId} and stored.",
                issuerId,
                lifted,
                document.Id
            );
    }

    // A figure in pence or cents is stored as filed until another report states it in pounds or euros. When this one
    // does, the page that prints the other's unit has to be read again. Reading that report sends none back in turn.
    private static async Task SendBackMinorUnits(
        EquiblesFinancialDbContext dbContext,
        Document document,
        CancellationToken cancellationToken
    )
    {
        var larger = PerShareScaleReplay
            .MinorUnitPairs(dbContext)
            .Where(pair =>
                pair.Smaller.EquityIssuerId == document.EquityIssuerId
                && pair.Smaller.AccessionNumber == document.AccessionNumber
            )
            .Select(pair => pair.Larger.AccessionNumber);
        await dbContext
            .Set<Document>()
            .Where(other =>
                other.EquityIssuerId == document.EquityIssuerId
                && larger.Contains(other.AccessionNumber)
                && other.XbrlStatus == XbrlCaptureStatus.Captured
                && other.XbrlFactsVersion >= XbrlFactExtractionService.MinorUnitReplayVersion
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(other => other.XbrlFactsVersion, 0)
                        .SetProperty(other => other.XbrlFactsAttempts, 0),
                cancellationToken
            );
    }

    // A text whose decimal separator its format does not have read a whole number before; the fill that now reads it
    // right would leave that row standing.
    private static async Task CorrectEarlierReads(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyList<(FinancialFact Fact, ParsedXbrlFact Filed)> fills,
        CancellationToken cancellationToken
    )
    {
        foreach (var (fact, filed) in fills)
        {
            if (filed.EarlierReadValue is not { } earlier)
                continue;
            await SlotOf(dbContext, fact)
                .Where(row => row.Value == earlier)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(row => row.Value, fact.Value)
                            .SetProperty(row => row.Decimals, fact.Decimals),
                    cancellationToken
                );
        }
    }

    // xBRL-JSON states no scale, and a ratio between filings proves nothing on its own, so a figure is corrected only
    // where the inline copy of the same report shows the scale on the very same value.
    private static async Task<List<Refusal>> FollowInlineCopy(
        EquiblesFinancialDbContext dbContext,
        Document document,
        IReadOnlyCollection<(FinancialFact Fact, ParsedXbrlFact Filed)> judged,
        IReadOnlyCollection<FinancialFactRefusal> recorded,
        CancellationToken cancellationToken
    )
    {
        var matches = judged
            .Select(fill =>
                (
                    fill.Fact,
                    Inline: InlineCorrections(recorded)
                        .Where(row =>
                            row.AccessionNumber != document.AccessionNumber
                            && SameFigure(row, fill.Fact)
                        )
                        .ToList()
                )
            )
            .Where(match => match.Inline.Count > 0)
            .ToList();
        if (matches.Count == 0)
            return [];
        var copies = await SameReport(dbContext, document, cancellationToken);
        return matches
            .Select(match =>
                (
                    match.Fact,
                    Inline: match.Inline.FirstOrDefault(row => copies.Contains(row.DocumentId))
                )
            )
            .Where(match => match.Inline != null)
            .Select(match => Refusal.Following(match.Fact, match.Inline))
            .ToList();
    }

    private async Task CorrectJsonCopies(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        var recorded = await Recorded(dbContext, issuerId, cancellationToken);
        var corrections = InlineCorrections(recorded).ToList();
        if (corrections.Count == 0)
            return;
        var inlineIds = corrections.Select(row => row.DocumentId).Distinct().ToList();
        var reports = await dbContext
            .Set<Document>()
            .Where(document => inlineIds.Contains(document.Id))
            .Select(document => new { document.Id, document.ReportingForDate })
            .ToDictionaryAsync(
                document => (Guid?)document.Id,
                document => document.ReportingForDate,
                cancellationToken
            );
        var copies = await dbContext
            .Set<Document>()
            .Where(document =>
                document.EquityIssuerId == issuerId
                && DocumentType.Esef.Contains(document.DocumentType)
                && document.XbrlType == XbrlType.JsonXbrl
            )
            .Select(document => new { document.Id, document.ReportingForDate })
            .ToListAsync(cancellationToken);
        if (copies.Count == 0)
            return;
        var copyIds = copies.Select(document => (Guid?)document.Id).ToList();
        var conceptIds = corrections.Select(row => row.FinancialConceptId).Distinct().ToList();
        var stored = await dbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact =>
                copyIds.Contains(fact.DocumentId)
                && fact.DimensionsKey == ""
                && conceptIds.Contains(fact.FinancialConceptId)
            )
            .ToListAsync(cancellationToken);
        var reportOf = copies.ToDictionary(
            document => (Guid?)document.Id,
            document => document.ReportingForDate
        );
        var refusals = stored
            .Select(fact =>
                (
                    Fact: fact,
                    Inline: corrections.FirstOrDefault(row =>
                        SameFigure(row, fact)
                        && reports.TryGetValue(row.DocumentId, out var report)
                        && report == reportOf[fact.DocumentId]
                    )
                )
            )
            .Where(match => match.Inline != null)
            .Select(match => Refusal.Following(match.Fact, match.Inline))
            .ToList();
        if (refusals.Count == 0)
            return;
        var keys = refusals.Select(refusal => refusal.Key).ToHashSet();
        await Write(
            dbContext,
            refusals,
            recorded.Where(row => keys.Contains(Slot.Of(row.ToFact()))).ToList(),
            cancellationToken
        );
    }

    private static IEnumerable<FinancialFactRefusal> InlineCorrections(
        IEnumerable<FinancialFactRefusal> recorded
    ) =>
        recorded.Where(row =>
            row.Rule == nameof(PerShareScaleRule.CorrectedPerShareScale)
            && Text(row, "proof") != nameof(PerShareScaleProof.InlineCopy)
        );

    private static bool SameFigure(FinancialFactRefusal filed, FinancialFact fact) =>
        filed.FinancialConceptId == fact.FinancialConceptId
        && filed.Unit == fact.Unit
        && filed.PeriodStart == fact.PeriodStart
        && filed.PeriodEnd == fact.PeriodEnd
        && (filed.Value == fact.Value || Number(filed, "earlierRead") == fact.Value);

    private static async Task<HashSet<Guid?>> SameReport(
        EquiblesFinancialDbContext dbContext,
        Document document,
        CancellationToken cancellationToken
    ) =>
        await dbContext
            .Set<Document>()
            .Where(other =>
                other.EquityIssuerId == document.EquityIssuerId
                && other.ReportingForDate == document.ReportingForDate
                && DocumentType.Esef.Contains(other.DocumentType)
            )
            .Select(other => (Guid?)other.Id)
            .ToHashSetAsync(cancellationToken);

    private static Task<List<FinancialFactRefusal>> Recorded(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .Where(row => row.EquityIssuerId == issuerId && Rules.Contains(row.Rule))
            .ToListAsync(cancellationToken);

    private static async Task<Evidence> LoadEvidence(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        List<Guid> conceptIds,
        CancellationToken cancellationToken
    )
    {
        var tags = await dbContext
            .Set<FinancialConcept>()
            .Where(concept => conceptIds.Contains(concept.Id))
            .ToDictionaryAsync(concept => concept.Id, concept => concept.Tag, cancellationToken);
        var shareTags = tags.Values.SelectMany(PerShareScale.WeightedShareTags).Distinct().ToList();
        var shareConcepts = await dbContext
            .Set<FinancialConcept>()
            .Where(concept =>
                concept.Taxonomy == FactTaxonomy.IfrsFull && shareTags.Contains(concept.Tag)
            )
            .ToDictionaryAsync(concept => concept.Id, concept => concept.Tag, cancellationToken);
        var read = conceptIds.Concat(shareConcepts.Keys).ToList();
        var stored = await dbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact =>
                fact.EquityIssuerId == issuerId
                && fact.DimensionsKey == ""
                && read.Contains(fact.FinancialConceptId)
            )
            .ToListAsync(cancellationToken);
        var splitDates = await StockSplitQueries
            .ForIssuers(dbContext, [issuerId])
            .Select(split => split.EffectiveDate)
            .Distinct()
            .ToListAsync(cancellationToken);
        return new Evidence(tags, shareConcepts, stored, splitDates);
    }

    private sealed record Evidence(
        Dictionary<Guid, string> Tags,
        Dictionary<Guid, string> ShareConcepts,
        List<FinancialFact> Stored,
        List<DateOnly> SplitDates
    )
    {
        public List<PerShareScaleWitness> Witnesses(FinancialFact fact, string tag) =>
            Stored
                .Where(other =>
                    other.FinancialConceptId == fact.FinancialConceptId
                    && other.Unit == fact.Unit
                    && other.PeriodStart == fact.PeriodStart
                    && other.PeriodEnd == fact.PeriodEnd
                    && other.AccessionNumber != fact.AccessionNumber
                )
                .OrderBy(other => other.FiledDate)
                .ThenBy(other => other.AccessionNumber, StringComparer.Ordinal)
                .Select(other => new PerShareScaleWitness(
                    other.AccessionNumber,
                    other.FiledDate,
                    other.PeriodEnd,
                    other.Value,
                    WeightedShares(tag, fact, other.AccessionNumber),
                    other.Form?.IsEsef() == true
                ))
                .ToList();

        public decimal? WeightedShares(string tag, FinancialFact fact, string accession) =>
            PerShareScale
                .WeightedShareTags(tag)
                .Select(shareTag =>
                    Stored
                        .FirstOrDefault(count =>
                            count.AccessionNumber == accession
                            && count.PeriodStart == fact.PeriodStart
                            && count.PeriodEnd == fact.PeriodEnd
                            && ShareConcepts.GetValueOrDefault(count.FinancialConceptId) == shareTag
                        )
                        ?.Value
                )
                .FirstOrDefault(count => count != null);
    }

    // Brings the stored rows and the ledger of these figures to the verdicts, in one transaction. A stored row is
    // touched only while it still holds the value as filed. `standing` holds the ledger rows the refusals replace.
    private async Task Write(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<Refusal> refusals,
        IReadOnlyCollection<FinancialFactRefusal> standing,
        CancellationToken cancellationToken,
        bool restore = false
    )
    {
        if (refusals.Count == 0 && standing.Count == 0)
            return;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                // A retried attempt starts from nothing the failed one tracked.
                dbContext.ChangeTracker.Clear();
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                var replaced = standing.Select(row => row.Id).ToList();
                if (replaced.Count > 0)
                    await dbContext
                        .Set<FinancialFactRefusal>()
                        .Where(row => replaced.Contains(row.Id))
                        .ExecuteDeleteAsync(cancellationToken);
                foreach (var refusal in refusals)
                {
                    var asFiled = AsFiled(dbContext, refusal);
                    if (refusal.Corrected is { } corrected)
                        await asFiled.ExecuteUpdateAsync(
                            setters =>
                                setters
                                    .SetProperty(fact => fact.Value, corrected)
                                    .SetProperty(fact => fact.Decimals, (int?)null),
                            cancellationToken
                        );
                    else
                        await asFiled.ExecuteDeleteAsync(cancellationToken);
                    dbContext.Add(refusal.ToRow(now));
                    if (restore)
                        await Restore(dbContext, refusal, cancellationToken);
                }
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            });
    }

    private static IQueryable<FinancialFact> AsFiled(
        EquiblesFinancialDbContext dbContext,
        Refusal refusal
    ) => SlotOf(dbContext, refusal.Fact).Where(row => row.Value == refusal.Filed);

    private static IQueryable<FinancialFact> SlotOf(
        EquiblesFinancialDbContext dbContext,
        FinancialFact fact
    ) =>
        dbContext
            .Set<FinancialFact>()
            .Where(row =>
                row.EquityIssuerId == fact.EquityIssuerId
                && row.FinancialConceptId == fact.FinancialConceptId
                && row.Unit == fact.Unit
                && row.PeriodStart == fact.PeriodStart
                && row.PeriodEnd == fact.PeriodEnd
                && row.AccessionNumber == fact.AccessionNumber
                && row.DimensionsKey == ""
                && DocumentType.Esef.Contains(row.Form)
            );

    // The unique index does not tell values apart, so a slot some other read filled keeps its row.
    private static async Task Restore(
        EquiblesFinancialDbContext dbContext,
        Refusal refusal,
        CancellationToken cancellationToken
    )
    {
        var fact = refusal.Fact;
        var taken = await dbContext
            .Set<FinancialFact>()
            .AnyAsync(
                row =>
                    row.EquityIssuerId == fact.EquityIssuerId
                    && row.FinancialConceptId == fact.FinancialConceptId
                    && row.Unit == fact.Unit
                    && row.PeriodStart == fact.PeriodStart
                    && row.PeriodEnd == fact.PeriodEnd
                    && row.AccessionNumber == fact.AccessionNumber
                    && row.DimensionsKey == "",
                cancellationToken
            );
        if (taken)
            return;
        // A document deleted since is no longer a link the fact can keep.
        if (
            fact.DocumentId is { } documentId
            && !await dbContext
                .Set<Document>()
                .AnyAsync(document => document.Id == documentId, cancellationToken)
        )
            fact.DocumentId = null;
        fact.Value = refusal.Corrected!.Value;
        fact.Decimals = null;
        dbContext.Add(fact);
    }

    private static int Scale(FinancialFactRefusal row) => (int)Number(row, "scale")!.Value;

    private static decimal? Number(FinancialFactRefusal row, string name)
    {
        using var evidence = JsonDocument.Parse(row.Evidence);
        return
            evidence.RootElement.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal()
            : null;
    }

    private static string Text(FinancialFactRefusal row, string name)
    {
        using var evidence = JsonDocument.Parse(row.Evidence);
        return evidence.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    // The unit is part of it: one report can state a figure in two currencies.
    private readonly record struct Slot(
        Guid ConceptId,
        string Unit,
        DateOnly Start,
        DateOnly End,
        string Accession
    )
    {
        public static Slot Of(FinancialFact fact) =>
            new(
                fact.FinancialConceptId,
                fact.Unit,
                fact.PeriodStart,
                fact.PeriodEnd,
                fact.AccessionNumber
            );
    }

    private sealed record Refusal(
        FinancialFact Fact,
        Slot Key,
        decimal Filed,
        decimal? EarlierRead,
        decimal? Corrected,
        int Scale,
        PerShareScaleFault Fault,
        PerShareScaleProof Proof,
        string Tag,
        PerShareScaleWitness Witness
    )
    {
        public static Refusal Of(
            FinancialFact fact,
            PerShareScaleVerdict verdict,
            decimal? earlierRead
        ) =>
            new(
                fact,
                Slot.Of(fact),
                verdict.Candidate.Value,
                earlierRead,
                verdict.IsCorrected ? verdict.Corrected : null,
                verdict.Candidate.Scale,
                verdict.Candidate.Fault,
                verdict.Proof,
                verdict.Candidate.Tag,
                verdict.Witness
            );

        public static Refusal Following(FinancialFact fact, FinancialFactRefusal inline)
        {
            var corrected = Number(inline, "corrected")!.Value;
            return new(
                fact,
                Slot.Of(fact),
                fact.Value,
                null,
                corrected,
                PerShareScaleGate.Scale(inline),
                Enum.Parse<PerShareScaleFault>(Text(inline, "fault")),
                PerShareScaleProof.InlineCopy,
                Text(inline, "tag"),
                new PerShareScaleWitness(
                    inline.AccessionNumber,
                    inline.FiledDate,
                    inline.PeriodEnd,
                    corrected,
                    null
                )
            );
        }

        public FinancialFactRefusal ToRow(DateTime now) =>
            new()
            {
                EquityIssuerId = Fact.EquityIssuerId,
                FinancialConceptId = Fact.FinancialConceptId,
                DocumentId = Fact.DocumentId,
                Unit = Fact.Unit,
                PeriodType = Fact.PeriodType,
                PeriodStart = Fact.PeriodStart,
                PeriodEnd = Fact.PeriodEnd,
                Value = Filed,
                FiscalYear = Fact.FiscalYear,
                FiscalPeriod = Fact.FiscalPeriod,
                Form = Fact.Form,
                FiledDate = Fact.FiledDate,
                AccessionNumber = Fact.AccessionNumber,
                Frame = Fact.Frame,
                DimensionsKey = Fact.DimensionsKey,
                Source = Fact.Source,
                Rule = (
                    Corrected != null
                        ? PerShareScaleRule.CorrectedPerShareScale
                        : PerShareScaleRule.UnprovenPerShareScale
                ).ToString(),
                Evidence = JsonSerializer.Serialize(
                    new
                    {
                        Tag,
                        Fault = Fault.ToString(),
                        Scale,
                        EarlierRead,
                        Corrected,
                        Proof = Proof.ToString(),
                        Against = Witness == null
                            ? []
                            : new[]
                            {
                                new
                                {
                                    Witness.Accession,
                                    Date = Witness.PeriodEnd.ToString("yyyy-MM-dd"),
                                    Tag,
                                    Fact.Unit,
                                    Filed = Witness.Filed.ToString("yyyy-MM-dd"),
                                    Witness.Value,
                                },
                            },
                    },
                    EvidenceJson
                ),
                EvaluatorVersion = PerShareScale.Version,
                RefusedAt = now,
            };
    }
}
