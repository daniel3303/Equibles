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
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Applies <see cref="PerShareScale"/> to a European report's consolidated per-share fills. A figure whose filed scale
/// is proven wrong is stored without it; one nothing settles is kept out of the store. Both leave the figure as filed
/// in <see cref="FinancialFactRefusal"/>, which is what a later filing lifts and what an xBRL-JSON copy of the same
/// report, which states no scale, follows. A JSON report without such a copy is judged against the other filings.
/// </summary>
/// <remarks>
/// Run it while the issuer is held (<see cref="BalanceSheetRefusalGate.Hold"/>), so two reports of one issuer never
/// judge each other half written. Stored rows are found by accession and <see cref="EsefXbrlOwnership"/>.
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
    /// as filed are corrected or removed here, because a fill never overwrites a stored value. A report that stores a
    /// hundred or a thousand times what this one now states is sent back to be read again first of all: the fills are stored in
    /// batches of their own, so a worker stopped in between must leave a needless read behind and never a lost one.
    /// </summary>
    internal async Task<List<FinancialFact>> JudgeFills(
        Document document,
        IReadOnlyCollection<ParsedXbrlFact> filing,
        IReadOnlyList<(FinancialFact Fact, ParsedXbrlFact Filed)> fills,
        IReadOnlyDictionary<Slot, decimal> storedBefore,
        CancellationToken cancellationToken
    )
    {
        var facts = fills.Select(fill => fill.Fact).ToList();
        if (document.DocumentType?.IsEsef() != true)
            return facts;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var issuerId = document.EquityIssuerId;
        var judged = fills.Where(fill => PerShareScale.Judges(fill.Filed)).ToList();
        var recorded = await Recorded(dbContext, issuerId, cancellationToken);
        if (judged.Count == 0 && recorded.Count == 0)
        {
            await CorrectEarlierReads(dbContext, fills, cancellationToken);
            return facts;
        }

        var isJson = document.XbrlType == XbrlType.JsonXbrl;
        var seen = judged.Select(fill => Slot.Of(fill.Fact)).ToHashSet();
        var reportRefusals = recorded
            .Where(row =>
                row.AccessionNumber == document.AccessionNumber
                && (row.DocumentId == null || row.DocumentId == document.Id)
            )
            .ToList();
        var standing = reportRefusals
            .Where(row => !isJson || seen.Contains(Slot.Of(row.ToFact())))
            .ToList();
        var refusals = isJson
            ? await FollowInlineCopy(dbContext, document, judged, recorded, cancellationToken)
            : [];
        var following = refusals.Select(refusal => refusal.Key).ToHashSet();
        var inDoubt = judged
            .Where(fill =>
                // A figure without a fault of its own can still be filed in pence or cents.
                fill.Fact.Value != 0
                && !following.Contains(Slot.Of(fill.Fact))
            )
            .ToList();
        if (inDoubt.Count > 0)
        {
            var evidence = await LoadEvidence(
                dbContext,
                issuerId,
                inDoubt.Select(fill => fill.Fact.FinancialConceptId).Distinct().ToList(),
                cancellationToken
            );
            var prior = standing
                .Where(row =>
                    isJson
                    && row.DocumentId == document.Id
                    && !FollowsInline(row)
                    && Text(row, "fault") == nameof(PerShareScaleFault.UnscaledCopy)
                )
                .ToDictionary(row => Slot.Of(row.ToFact()));
            // A currency change can move a disputed amount to another slot without settling it.
            var inherited = reportRefusals
                .Where(row => isJson && FollowsInline(row))
                .Select(row => (Slot.Of(row.ToFact()) with { Unit = null }, row.Value))
                .ToHashSet();
            var candidates = inDoubt
                .Select(fill =>
                    Candidate(
                        fill,
                        filing,
                        evidence,
                        document,
                        prior.GetValueOrDefault(Slot.Of(fill.Fact))?.Value == fill.Fact.Value
                            || inherited.Contains(
                                (Slot.Of(fill.Fact) with { Unit = null }, fill.Fact.Value)
                            )
                    )
                )
                .ToList();
            var verdicts = PerShareScale.Judge(candidates, evidence.SplitDates);
            foreach (var ((fact, filed), verdict) in inDoubt.Zip(verdicts))
            {
                if (verdict.Proof == PerShareScaleProof.LeftAsFiled && !verdict.IsCorrected)
                    continue;
                refusals.Add(Refusal.Of(fact, verdict, filed.EarlierReadValue));
            }
        }

        var refused = refusals.ToDictionary(refusal => refusal.Key);
        await SendBackLarger(
            dbContext,
            issuerId,
            NewlyStated(judged, refused, standing, storedBefore),
            cancellationToken
        );
        await CorrectEarlierReads(dbContext, fills, cancellationToken);
        await Write(
            dbContext,
            issuerId,
            refusals,
            standing,
            asFiled: facts,
            restore: false,
            storedBefore,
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

    private static PerShareScaleCandidate Candidate(
        (FinancialFact Fact, ParsedXbrlFact Filed) fill,
        IReadOnlyCollection<ParsedXbrlFact> filing,
        Evidence evidence,
        Document document,
        bool previouslyDisputed
    )
    {
        var (fact, filed) = fill;
        var witnesses = evidence.Witnesses(fact, filed.Tag, document.ReportingForDate);
        var (fault, scale) =
            document.XbrlType == XbrlType.JsonXbrl
                ? PerShareScale.ScaleOverOtherFilings(fact.Value, witnesses) is { } over
                    ? (PerShareScaleFault.UnscaledCopy, over)
                    : previouslyDisputed
                        ? (PerShareScaleFault.UnscaledCopy, 0)
                        : (PerShareScaleFault.MinorUnit, 0)
                : PerShareScale.Fault(filed) is { } own
                    ? (own, PerShareScale.SuspectScale(filed))
                    : (PerShareScaleFault.MinorUnit, 0);
        return new PerShareScaleCandidate(
            fault,
            filed.Tag,
            fact.Unit,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.Value,
            scale,
            fact.FiledDate,
            PerShareScale.WeightedShareCount(filed.Tag, fact.PeriodStart, fact.PeriodEnd, filing),
            PerShareScale.OwnProduct(filed, filing, scale),
            witnesses,
            PerShareScale.UnitAsFiled(filed),
            PerShareScale.OwnRatio(filed, filing),
            filed.HasRestatedUnit
        );
    }

    /// <summary>
    /// Judges the issuer's stored and withheld figures again once the document's facts are stored: this filing may state
    /// one without the scale. A withheld figure so settled is stored, and an xBRL-JSON copy follows its inline one.
    /// </summary>
    internal async Task LiftProven(
        Document document,
        IReadOnlyDictionary<Slot, decimal> storedBefore,
        CancellationToken cancellationToken
    )
    {
        if (document.DocumentType?.IsEsef() != true)
            return;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var issuerId = document.EquityIssuerId;
        // An indirect settlement can erase the sole replay trigger before a restart. Leave the
        // whole JSON document for its own read, including a change to following an inline copy.
        var pending = await PerShareScaleReplay
            .JsonLineEvidence(
                dbContext,
                dbContext
                    .Set<Document>()
                    .Where(d => d.EquityIssuerId == issuerId && d.Id != document.Id)
            )
            .Select(d => d.Id)
            .ToHashSetAsync(cancellationToken);
        var lifted = 0;
        while (true)
        {
            var settled = await SettleWithheld(
                dbContext,
                document,
                pending,
                storedBefore,
                cancellationToken
            );
            if (settled == 0)
                break;
            lifted += settled;
        }
        await SettleJsonCopies(dbContext, issuerId, pending, storedBefore, cancellationToken);
        if (lifted > 0)
            _logger.LogInformation(
                "Per-share figures of issuer {IssuerId}: {Lifted} withheld ones settled by document {DocumentId} and stored.",
                issuerId,
                lifted,
                document.Id
            );
    }

    private async Task<int> SettleWithheld(
        EquiblesFinancialDbContext dbContext,
        Document document,
        HashSet<Guid> pending,
        IReadOnlyDictionary<Slot, decimal> storedBefore,
        CancellationToken cancellationToken
    )
    {
        var issuerId = document.EquityIssuerId;
        // The current JSON read had both basic and diluted earnings. Judging just its
        // refusals again could overturn a decision made with the missing half of the pair.
        var recorded = await Recorded(dbContext, issuerId, cancellationToken);
        var independent = recorded.Where(row =>
            !FollowsInline(row)
            && !(row.DocumentId is { } id && pending.Contains(id))
            && (document.XbrlType != XbrlType.JsonXbrl || row.DocumentId != document.Id)
        );
        // Corrected JSON years are context, never fresh fills. Compare their filed values and
        // today's witnesses, so an inherited refusal cannot become evidence for the next year.
        var context = independent
            .GroupBy(row => (row.DocumentId, row.AccessionNumber))
            .Where(file =>
                file.Any(row => row.Rule == nameof(PerShareScaleRule.UnprovenPerShareScale))
            )
            .SelectMany(file =>
                file.Any(row => Text(row, "fault") == nameof(PerShareScaleFault.UnscaledCopy))
                    ? file
                    : file.Where(row => row.Rule == nameof(PerShareScaleRule.UnprovenPerShareScale))
            )
            .ToList();
        if (context.Count == 0)
            return 0;
        var evidence = await LoadEvidence(
            dbContext,
            issuerId,
            context.Select(row => row.FinancialConceptId).Distinct().ToList(),
            cancellationToken
        );
        var refusals = new List<Refusal>();
        var released = new List<FinancialFact>();
        var toRead = new List<string>();
        var inMainUnit = recorded
            .Where(row => Number(row, "beforeUnit") != null)
            .Select(row => row.AccessionNumber)
            .ToHashSet();
        foreach (var filing in context.GroupBy(row => (row.DocumentId, row.AccessionNumber)))
        {
            var candidates = filing
                .Select(row =>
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
                        Enum.TryParse<PerShareScaleProduct>(Text(row, "product"), out var product)
                            ? product
                            : PerShareScaleProduct.Silent,
                        evidence.Witnesses(fact, tag, evidence.ReportDate(row)),
                        Enum.TryParse<PrintedPerShareUnit>(Text(row, "printedUnit"), out var unit)
                            ? unit
                            : PrintedPerShareUnit.None,
                        Number(row, "ownRatio"),
                        Flag(row, "restated")
                    );
                })
                .ToList();
            var verdicts = PerShareScale.Judge(candidates, evidence.SplitDates);
            foreach (var (row, verdict) in filing.Zip(verdicts))
            {
                if (
                    row.Rule != nameof(PerShareScaleRule.UnprovenPerShareScale)
                    || verdict.Proof == PerShareScaleProof.None
                )
                    continue;
                // Basic and diluted are judged for their unit together, and only a new read has both. The report just read
                // had both, so it is never sent back by itself.
                if (
                    filing.Key.AccessionNumber != document.AccessionNumber
                    && (
                        inMainUnit.Contains(filing.Key.AccessionNumber)
                        || PerShareScale.IsStatedInMinorUnit(verdict)
                    )
                )
                {
                    // A unit proof rejected by the full pair must not reopen an otherwise
                    // complete JSON document each time an unrelated filing is read.
                    var slot = Slot.Of(row.ToFact()) with
                    {
                        Accession = document.AccessionNumber,
                    };
                    if (
                        verdict.Candidate.Fault != PerShareScaleFault.UnscaledCopy
                        || verdict.Candidate.Witnesses.Any(w =>
                            w.Accession == document.AccessionNumber
                            && !IsStoredAs(storedBefore, (slot, w.Value))
                        )
                    )
                        toRead.Add(filing.Key.AccessionNumber);
                }
                else if (verdict.IsCorrected)
                    refusals.Add(Refusal.Of(row.ToFact(), verdict, Number(row, "earlierRead")));
                else
                    released.Add(row.ToFact());
            }
        }
        await ReadAgain(dbContext, issuerId, toRead, cancellationToken);
        if (refusals.Count == 0 && released.Count == 0)
            return 0;
        var keys = refusals
            .Select(refusal => refusal.Key)
            .Concat(released.Select(Slot.Of))
            .ToHashSet();
        return await Write(
            dbContext,
            issuerId,
            refusals,
            context.Where(row => keys.Contains(Slot.Of(row.ToFact()))).ToList(),
            released,
            restore: true,
            storedBefore,
            cancellationToken
        );
    }

    // The figures of this read that the store does not hold yet. One that keeps its stored value counts for nothing: two
    // reports that each keep the larger of two figures would otherwise send each other back for ever.
    private static IEnumerable<(Slot Slot, decimal Value)> NewlyStated(
        IEnumerable<(FinancialFact Fact, ParsedXbrlFact Filed)> judged,
        IReadOnlyDictionary<Slot, Refusal> refused,
        IEnumerable<FinancialFactRefusal> standing,
        IReadOnlyDictionary<Slot, decimal> storedBefore
    )
    {
        var corrections = standing.ToDictionary(
            row => Slot.Of(row.ToFact()),
            row => Number(row, "corrected")
        );
        foreach (var (fact, filed) in judged)
        {
            var slot = Slot.Of(fact);
            var value = refused.TryGetValue(slot, out var refusal) ? refusal.Corrected : fact.Value;
            if (value is not { } stated)
                continue;
            // A stored value is replaced only where this gate or an earlier read of the same text put it.
            if (
                !storedBefore.TryGetValue(slot, out var stored)
                || stored != stated
                    && (
                        stored == fact.Value
                        || stored == filed.EarlierReadValue
                        || stored == corrections.GetValueOrDefault(slot)
                    )
            )
                yield return (slot, stated);
        }
    }

    private static bool IsStoredAs(
        IReadOnlyDictionary<Slot, decimal> storedBefore,
        (Slot Slot, decimal Value) figure
    ) => storedBefore.TryGetValue(figure.Slot, out var stored) && stored == figure.Value;

    // A figure filed with one group of digits (3,841) stays as filed until another report contradicts it, and a JSON
    // figure until one states it smaller; one in pence or cents until one states it in pounds or euros. When a report does,
    // the page of the other has to be read again to be judged.
    private static async Task SendBackLarger(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IEnumerable<(Slot Slot, decimal Value)> figures,
        CancellationToken cancellationToken
    )
    {
        var stated = figures
            .Where(figure => figure.Value != 0)
            .ToLookup(figure => figure.Slot with { Accession = null });
        if (stated.Count == 0)
            return;
        var conceptIds = stated.Select(figure => figure.Key.ConceptId).Distinct().ToList();
        var larger = (
            await PerShareScaleReplay
                .PerShareFigures(dbContext, conceptIds)
                .Where(fact => fact.EquityIssuerId == issuerId)
                .ToListAsync(cancellationToken)
        )
            .Where(fact =>
                stated[Slot.Of(fact) with { Accession = null }]
                    .Any(small =>
                        small.Slot.Accession != fact.AccessionNumber
                        && (
                            PerShareScale.IsScaledCopyOf(fact.Value, small.Value)
                            || PerShareScale.IsMinorUnitOf(fact.Value, small.Value)
                        )
                    )
            )
            .Select(fact => fact.AccessionNumber)
            .Distinct()
            .ToList();
        await ReadAgain(dbContext, issuerId, larger, cancellationToken);
    }

    private static async Task ReadAgain(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        List<string> accessions,
        CancellationToken cancellationToken
    )
    {
        if (accessions.Count == 0)
            return;
        var reports = dbContext
            .Set<Document>()
            .Where(other =>
                other.EquityIssuerId == issuerId
                && accessions.Contains(other.AccessionNumber)
                && DocumentType.Esef.Contains(other.DocumentType)
                && other.XbrlStatus == XbrlCaptureStatus.Captured
                && other.XbrlFactsVersion >= XbrlFactExtractionService.PerShareScaleReplayVersion
            );
        // A pending JSON replay already owns the next read, including its retry limit.
        var pending = PerShareScaleReplay.JsonLineEvidence(dbContext, reports).Select(d => d.Id);
        await reports
            .Where(other => !pending.Contains(other.Id))
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(other => other.XbrlFactsVersion, 0)
                        .SetProperty(other => other.XbrlFactsAttempts, 0),
                cancellationToken
            );
    }

    /// <summary>The document's per-share figures as stored before a read, for the gate to tell what the read adds.</summary>
    internal async Task<IReadOnlyDictionary<Slot, decimal>> StoredFigures(
        Document document,
        CancellationToken cancellationToken
    )
    {
        if (document.DocumentType?.IsEsef() != true)
            return new Dictionary<Slot, decimal>();
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var concepts = await PerShareScaleReplay.PerShareConcepts(dbContext, cancellationToken);
        return (await StoredFigures(dbContext, document, concepts, cancellationToken)).ToDictionary(
            Slot.Of,
            fact => fact.Value
        );
    }

    private static Task<List<FinancialFact>> StoredFigures(
        EquiblesFinancialDbContext dbContext,
        Document document,
        List<Guid> conceptIds,
        CancellationToken cancellationToken
    ) =>
        PerShareScaleReplay
            .PerShareFigures(dbContext, conceptIds)
            .Where(fact =>
                fact.EquityIssuerId == document.EquityIssuerId
                && fact.AccessionNumber == document.AccessionNumber
                && (fact.DocumentId == null || fact.DocumentId == document.Id)
            )
            .ToListAsync(cancellationToken);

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

    // xBRL-JSON states no scale. Where the inline copy of the same report shows one on the very same value, that copy's
    // verdict holds for this one too, whichever it is.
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
                    Inline: recorded
                        .Where(row =>
                            row.AccessionNumber != document.AccessionNumber
                            && !FollowsInline(row)
                            && SameFigure(row, fill.Fact)
                        )
                        .ToList()
                )
            )
            .Where(match => match.Inline.Count > 0)
            .ToList();
        if (matches.Count == 0)
            return [];
        var inlineCopies = await InlineCopies(dbContext, document, cancellationToken);
        return matches
            .Select(match =>
                (
                    match.Fact,
                    Inline: match.Inline.FirstOrDefault(row =>
                        inlineCopies.Contains((row.DocumentId, row.AccessionNumber, row.Form))
                    )
                )
            )
            .Where(match => match.Inline != null)
            .Select(match => Refusal.Following(match.Fact, match.Inline))
            .ToList();
    }

    // Brings every JSON copy of the issuer to what its inline copy established in the same unit.
    private async Task SettleJsonCopies(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        HashSet<Guid> pending,
        IReadOnlyDictionary<Slot, decimal> storedBefore,
        CancellationToken cancellationToken
    )
    {
        var recorded = await Recorded(dbContext, issuerId, cancellationToken);
        if (recorded.Count == 0)
            return;
        var reports = await dbContext
            .Set<Document>()
            .Where(document =>
                document.EquityIssuerId == issuerId
                && DocumentType.Esef.Contains(document.DocumentType)
            )
            .Select(document => new
            {
                document.Id,
                document.AccessionNumber,
                document.DocumentType,
                document.ReportingForDate,
                document.XbrlType,
                document.XbrlStatus,
            })
            .ToListAsync(cancellationToken);
        var reportOf = reports.ToDictionary(
            document => (Guid?)document.Id,
            document => document.ReportingForDate
        );
        var copyIds = reports
            .Where(document => document.XbrlType == XbrlType.JsonXbrl)
            .Select(document => (Guid?)document.Id)
            .ToList();
        var inlineReports = reports
            .Where(document =>
                document.XbrlStatus == XbrlCaptureStatus.Captured
                && document.XbrlType is XbrlType.InlineIxbrl or XbrlType.StandaloneXbrl
            )
            .ToDictionary(document => document.Id);
        // A JSON verdict left behind when the envelope or filing changes cannot confirm another copy.
        var verdicts = recorded
            .Where(row =>
                row.DocumentId is { } id
                && inlineReports.TryGetValue(id, out var report)
                && row.AccessionNumber == report.AccessionNumber
                && row.Form == report.DocumentType
                && !FollowsInline(row)
            )
            .ToList();
        if (verdicts.Count == 0 && !recorded.Any(FollowsInline))
            return;
        var settled = recorded
            .Where(row => copyIds.Contains(row.DocumentId))
            .ToDictionary(row => Slot.Of(row.ToFact()));
        var conceptIds = verdicts.Select(row => row.FinancialConceptId).Distinct().ToList();
        var owned = dbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(EsefXbrlOwnership.Fact)
            .Where(fact => fact.EquityIssuerId == issuerId && fact.DimensionsKey == "");
        var stored = await owned
            .Where(fact =>
                copyIds.Contains(fact.DocumentId) && conceptIds.Contains(fact.FinancialConceptId)
            )
            .ToListAsync(cancellationToken);
        // A figure already settled is compared as filed, not as stored.
        var copies = stored
            .Where(fact => !settled.ContainsKey(Slot.Of(fact)))
            .Concat(settled.Values.Select(row => row.ToFact()));
        var refusals = new List<Refusal>();
        var released = new List<FinancialFact>();
        foreach (var fact in copies)
        {
            if (fact.DocumentId is { } id && pending.Contains(id))
                continue;
            var row = settled.GetValueOrDefault(Slot.Of(fact));
            var inline = verdicts.FirstOrDefault(verdict =>
                SameFigure(verdict, fact)
                && verdict.DocumentId is { } inlineId
                && reportOf.TryGetValue(inlineId, out var report)
                && fact.DocumentId is { } copyId
                && report == reportOf[copyId]
            );
            if (inline == null)
            {
                if (row != null && FollowsInline(row))
                    released.Add(fact);
            }
            else if (
                row == null
                || !FollowsInline(row)
                || Number(row, "corrected") != Number(inline, "corrected")
            )
                refusals.Add(Refusal.Following(fact, inline));
        }
        if (released.Count > 0)
        {
            // Losing an inline refusal gives no evidence that the amount is right as filed.
            var releaseConcepts = released
                .Select(fact => fact.FinancialConceptId)
                .Distinct()
                .ToList();
            var inlineIds = inlineReports.Keys.Select(id => (Guid?)id).ToList();
            var published = await owned
                .Where(fact =>
                    inlineIds.Contains(fact.DocumentId)
                    && releaseConcepts.Contains(fact.FinancialConceptId)
                    && fact.Document.AccessionNumber == fact.AccessionNumber
                    && fact.Document.DocumentType == fact.Form
                )
                .ToListAsync(cancellationToken);
            var confirmed = published
                .Select(fact =>
                    (Slot.Of(fact) with { Accession = null }, fact.Value, reportOf[fact.DocumentId])
                )
                .ToHashSet();
            released.RemoveAll(fact =>
                !confirmed.Contains(
                    (Slot.Of(fact) with { Accession = null }, fact.Value, reportOf[fact.DocumentId])
                )
            );
        }
        if (refusals.Count == 0 && released.Count == 0)
            return;
        await Write(
            dbContext,
            issuerId,
            refusals,
            refusals
                .Select(refusal => refusal.Key)
                .Concat(released.Select(Slot.Of))
                .Select(key => settled.GetValueOrDefault(key))
                .Where(row => row != null)
                .ToList(),
            released,
            restore: true,
            storedBefore,
            cancellationToken
        );
    }

    private static bool FollowsInline(FinancialFactRefusal row) =>
        Text(row, "proof") == nameof(PerShareScaleProof.InlineCopy);

    private static bool SameFigure(FinancialFactRefusal filed, FinancialFact fact) =>
        filed.FinancialConceptId == fact.FinancialConceptId
        && filed.Unit == fact.Unit
        && filed.PeriodStart == fact.PeriodStart
        && filed.PeriodEnd == fact.PeriodEnd
        && (filed.Value == fact.Value || Number(filed, "earlierRead") == fact.Value);

    private static async Task<
        HashSet<(Guid? Id, string Accession, DocumentType Form)>
    > InlineCopies(
        EquiblesFinancialDbContext dbContext,
        Document document,
        CancellationToken cancellationToken
    )
    {
        var copies = await dbContext
            .Set<Document>()
            .Where(other =>
                other.EquityIssuerId == document.EquityIssuerId
                && other.ReportingForDate == document.ReportingForDate
                && other.XbrlStatus == XbrlCaptureStatus.Captured
                && (
                    other.XbrlType == XbrlType.InlineIxbrl
                    || other.XbrlType == XbrlType.StandaloneXbrl
                )
                && DocumentType.Esef.Contains(other.DocumentType)
            )
            .Select(other => new
            {
                other.Id,
                other.AccessionNumber,
                other.DocumentType,
            })
            .ToListAsync(cancellationToken);
        return copies
            .Select(copy => ((Guid?)copy.Id, copy.AccessionNumber, copy.DocumentType))
            .ToHashSet();
    }

    private static Task<List<FinancialFactRefusal>> Recorded(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .Where(EsefXbrlOwnership.Refusal)
            .Where(row =>
                row.EquityIssuerId == issuerId
                && row.DimensionsKey == ""
                && Rules.Contains(row.Rule)
            )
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
                && EsefXbrlOwnership.StructuredSources.Contains(fact.Source)
            )
            .ToListAsync(cancellationToken);
        var splitDates = await StockSplitQueries
            .ForIssuers(dbContext, [issuerId])
            .Select(split => split.EffectiveDate)
            .Distinct()
            .ToListAsync(cancellationToken);
        var reports = await dbContext
            .Set<Document>()
            .Where(document =>
                document.EquityIssuerId == issuerId
                && DocumentType.Esef.Contains(document.DocumentType)
                && document.AccessionNumber != null
            )
            .Select(document => new
            {
                document.AccessionNumber,
                document.ReportingForDate,
                document.XbrlType,
            })
            .ToListAsync(cancellationToken);
        var beforeUnit = (await Recorded(dbContext, issuerId, cancellationToken))
            .Where(row => Number(row, "beforeUnit") != null)
            .ToDictionary(row => Slot.Of(row.ToFact()), row => Number(row, "beforeUnit"));
        return new Evidence(
            tags,
            shareConcepts,
            stored,
            beforeUnit,
            splitDates,
            reports
                .DistinctBy(document => document.AccessionNumber)
                .ToDictionary(
                    document => document.AccessionNumber,
                    document => (document.ReportingForDate, document.XbrlType)
                )
        );
    }

    private sealed record Evidence(
        Dictionary<Guid, string> Tags,
        Dictionary<Guid, string> ShareConcepts,
        List<FinancialFact> Stored,
        Dictionary<Slot, decimal?> BeforeUnit,
        List<DateOnly> SplitDates,
        Dictionary<string, (DateOnly ReportDate, XbrlType? Type)> Reports
    )
    {
        public DateOnly? ReportDate(FinancialFactRefusal row) =>
            Reports.TryGetValue(row.AccessionNumber, out var report) ? report.ReportDate : null;

        private PerShareScaleCopy Copy(string accession, DateOnly? reportDate) =>
            !Reports.TryGetValue(accession, out var report) ? PerShareScaleCopy.OtherReport
            : report.Type == XbrlType.JsonXbrl ? PerShareScaleCopy.Json
            : report.ReportDate == reportDate ? PerShareScaleCopy.SameReport
            : PerShareScaleCopy.OtherReport;

        public List<PerShareScaleWitness> Witnesses(
            FinancialFact fact,
            string tag,
            DateOnly? reportDate
        ) =>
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
                    Copy(other.AccessionNumber, reportDate),
                    other.Form?.IsEsef() == true,
                    BeforeUnit.GetValueOrDefault(Slot.Of(other))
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

    // Brings the stored rows and the ledger of these figures to the verdicts, in one transaction. `standing` holds the
    // ledger rows the verdicts replace; a figure of `asFiled` with a standing row and no refusal goes back to its filed
    // value. A stored row is touched only while it holds the value as filed or the one the standing row corrected it to.
    private async Task<int> Write(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<Refusal> refusals,
        IReadOnlyCollection<FinancialFactRefusal> standing,
        IEnumerable<FinancialFact> asFiled,
        bool restore,
        IReadOnlyDictionary<Slot, decimal> storedBefore,
        CancellationToken cancellationToken
    )
    {
        if (refusals.Count == 0 && standing.Count == 0)
            return 0;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var previous = standing.ToDictionary(row => Slot.Of(row.ToFact()));
        var refused = refusals.Select(refusal => refusal.Key).ToHashSet();
        var released = asFiled
            .Where(fact => previous.ContainsKey(Slot.Of(fact)) && !refused.Contains(Slot.Of(fact)))
            .ToList();
        return await dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                // A retried attempt starts from nothing the failed one tracked.
                dbContext.ChangeTracker.Clear();
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                var ledger = dbContext.Set<FinancialFactRefusal>().Where(EsefXbrlOwnership.Refusal);
                var replaced = standing.Select(row => row.Id).ToHashSet();
                var restored = new List<(Slot Slot, decimal Value)>();
                var recorded = 0;
                foreach (var refusal in refusals)
                {
                    var old = previous.GetValueOrDefault(refusal.Key);
                    var row = refusal.ToRow(now);
                    if (old?.Rule == row.Rule)
                        await ledger
                            .Where(prior => prior.Id == old.Id)
                            .ExecuteDeleteAsync(cancellationToken);
                    if (
                        await FinancialFactStorage
                            .InsertRefusals(dbContext, [row])
                            .RunAsync(cancellationToken) == 0
                    )
                    {
                        if (old != null)
                            replaced.Remove(old.Id);
                        continue;
                    }
                    recorded++;
                    var earlier = old == null ? null : Number(old, "corrected");
                    var stored = SlotOf(dbContext, refusal.Fact)
                        .Where(row => row.Value == refusal.Filed || row.Value == earlier);
                    if (refusal.Corrected is { } corrected)
                        await stored.ExecuteUpdateAsync(
                            setters =>
                                setters
                                    .SetProperty(fact => fact.Value, corrected)
                                    .SetProperty(fact => fact.Decimals, (int?)null),
                            cancellationToken
                        );
                    else
                        await stored.ExecuteDeleteAsync(cancellationToken);
                    if (
                        restore
                        && refusal.Corrected is { } value
                        && await Restore(dbContext, refusal.Fact, value, cancellationToken)
                    )
                        restored.Add((refusal.Key, value));
                }
                foreach (var fact in released)
                {
                    if (Number(previous[Slot.Of(fact)], "corrected") is { } earlier)
                        await SlotOf(dbContext, fact)
                            .Where(row => row.Value == earlier)
                            .ExecuteUpdateAsync(
                                setters =>
                                    setters
                                        .SetProperty(row => row.Value, fact.Value)
                                        .SetProperty(row => row.Decimals, fact.Decimals),
                                cancellationToken
                            );
                    if (restore && await Restore(dbContext, fact, fact.Value, cancellationToken))
                        restored.Add((Slot.Of(fact), fact.Value));
                }
                if (replaced.Count > 0)
                    await ledger
                        .Where(row => replaced.Contains(row.Id))
                        .ExecuteDeleteAsync(cancellationToken);
                if (restore)
                    await SendBackLarger(
                        dbContext,
                        issuerId,
                        restored.Where(figure => !IsStoredAs(storedBefore, figure)),
                        cancellationToken
                    );
                await transaction.CommitAsync(cancellationToken);
                return recorded + released.Count;
            });
    }

    private static IQueryable<FinancialFact> SlotOf(
        EquiblesFinancialDbContext dbContext,
        FinancialFact fact
    ) =>
        dbContext
            .Set<FinancialFact>()
            .Where(EsefXbrlOwnership.Fact)
            .Where(row =>
                row.EquityIssuerId == fact.EquityIssuerId
                && row.FinancialConceptId == fact.FinancialConceptId
                && row.Unit == fact.Unit
                && row.PeriodStart == fact.PeriodStart
                && row.PeriodEnd == fact.PeriodEnd
                && row.AccessionNumber == fact.AccessionNumber
                && row.DimensionsKey == fact.DimensionsKey
                && (row.DocumentId == null || row.DocumentId == fact.DocumentId)
            );

    private static async Task<bool> Restore(
        EquiblesFinancialDbContext dbContext,
        FinancialFact fact,
        decimal value,
        CancellationToken cancellationToken
    )
    {
        // A document deleted since is no longer a link the fact can keep.
        var originalDocument = fact.DocumentId;
        if (
            fact.DocumentId is { } documentId
            && !await dbContext
                .Set<Document>()
                .AnyAsync(document => document.Id == documentId, cancellationToken)
        )
            fact.DocumentId = null;
        fact.Value = value;
        fact.Decimals = null;
        var upsert = dbContext
            .Set<FinancialFact>()
            .Upsert(fact)
            .On(FinancialFactStorage.ConflictKey);
        var written =
            fact.Source == FinancialFactSource.FilingXbrl && fact.DocumentId != null
                ? await FinancialFactStorage.PublishEsef(
                    upsert,
                    fillOnly: false,
                    refreshFiscalIdentity: true,
                    refreshStructuredRows: false,
                    cancellationToken
                )
                : await upsert.NoUpdate().RunAsync(cancellationToken);
        fact.DocumentId = originalDocument;
        return written > 0
            || await SlotOf(dbContext, fact).AnyAsync(row => row.Value == value, cancellationToken);
    }

    private static int Scale(FinancialFactRefusal row) => (int)(Number(row, "scale") ?? 0);

    private static decimal? Number(FinancialFactRefusal row, string name)
    {
        using var evidence = JsonDocument.Parse(row.Evidence);
        return
            evidence.RootElement.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal()
            : null;
    }

    private static bool Flag(FinancialFactRefusal row, string name)
    {
        using var evidence = JsonDocument.Parse(row.Evidence);
        return evidence.RootElement.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.True;
    }

    private static string Text(FinancialFactRefusal row, string name)
    {
        using var evidence = JsonDocument.Parse(row.Evidence);
        return evidence.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    // The unit is part of it: one report can state a figure in two currencies.
    internal readonly record struct Slot(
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
        PerShareScaleProduct Product,
        string Tag,
        IReadOnlyList<PerShareScaleWitness> Against,
        PerShareUnitProof Unit = PerShareUnitProof.None,
        decimal? BeforeUnit = null,
        PrintedPerShareUnit PrintedUnit = PrintedPerShareUnit.None,
        decimal? OwnRatio = null,
        bool Restated = false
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
                verdict.Candidate.Product,
                verdict.Candidate.Tag,
                new[] { verdict.Witness, verdict.UnitWitness }.Where(w => w != null).ToList(),
                verdict.Unit,
                verdict.Unit == PerShareUnitProof.None ? null : verdict.InFiledUnit,
                verdict.Candidate.PrintedUnit,
                verdict.Candidate.OwnRatio,
                verdict.Candidate.IsRestated
            );

        public static Refusal Following(FinancialFact fact, FinancialFactRefusal inline)
        {
            var corrected = Number(inline, "corrected");
            return new(
                fact,
                Slot.Of(fact),
                fact.Value,
                null,
                corrected,
                PerShareScaleGate.Scale(inline),
                Enum.Parse<PerShareScaleFault>(Text(inline, "fault")),
                PerShareScaleProof.InlineCopy,
                PerShareScaleProduct.Silent,
                Text(inline, "tag"),
                [
                    new PerShareScaleWitness(
                        inline.AccessionNumber,
                        inline.FiledDate,
                        inline.PeriodEnd,
                        corrected ?? inline.Value,
                        null
                    ),
                ],
                BeforeUnit: Number(inline, "beforeUnit")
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
                        Product = Product.ToString(),
                        UnitProof = Unit.ToString(),
                        BeforeUnit,
                        PrintedUnit = PrintedUnit.ToString(),
                        OwnRatio,
                        Restated,
                        Against = Against.Select(witness => new
                        {
                            witness.Accession,
                            Date = witness.PeriodEnd.ToString("yyyy-MM-dd"),
                            Tag,
                            Fact.Unit,
                            Filed = witness.Filed.ToString("yyyy-MM-dd"),
                            witness.Value,
                        }),
                    },
                    EvidenceJson
                ),
                EvaluatorVersion = PerShareScale.Version,
                RefusedAt = now,
            };
    }
}
