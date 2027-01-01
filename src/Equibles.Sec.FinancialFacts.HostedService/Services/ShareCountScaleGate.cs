using System.Text.Json;
using System.Text.Json.Nodes;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Brings an SEC filer's stored share counts to the verdicts of <see cref="ShareCountScale"/>: a count proven to be at
/// another scale is stored at it, a refused one is removed, and both are kept as filed in
/// <see cref="ShareCountScaleDecision"/>, from which <see cref="Undo"/> restores every row. Each judgement reads the
/// counts as filed and goes through the filing days again, so it comes out the same whichever filing arrived first, and
/// the ledger holds what each day supported. The stored count follows the last day.
/// </summary>
/// <remarks>
/// No import calls it yet: an import stores the count as filed again, so switching a family on means settling it inside
/// both import lanes and raising their version. Run <see cref="Settle"/> and <see cref="Undo"/> while the issuer is held
/// (<see cref="BalanceSheetRefusalGate.Hold"/>).
/// </remarks>
[Service]
public class ShareCountScaleGate
{
    private const string PriceCurrency = "USD";

    private const decimal MostCloseDrift = 0.01m;

    private static readonly JsonSerializerOptions EvidenceJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ShareCountScaleGate> _logger;
    private readonly TimeProvider _timeProvider;

    public ShareCountScaleGate(
        IServiceScopeFactory scopeFactory,
        ILogger<ShareCountScaleGate> logger,
        TimeProvider timeProvider = null
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The verdicts on the issuer's counts as filed, for every day one held. Reads only.</summary>
    public async Task<List<ShareCountScaleVerdict>> Judge(
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var known = await Load(dbContext, issuerId, null, cancellationToken);
        return [.. known.Verdicts.Select(pair => pair.Verdict)];
    }

    /// <summary>
    /// Stores the verdicts on the given families and returns how many decisions began or ended. Counts of a family left
    /// out stay as they are.
    /// </summary>
    /// <param name="imported">
    /// The facts the calling import has just stored, or found stored as it states them. They are as filed whatever their
    /// value: one that now states the proven value reads the same in the store as this gate's own correction, and only the
    /// import knows it came from the filing.
    /// </param>
    public async Task<int> Settle(
        Guid issuerId,
        IReadOnlyCollection<ShareCountFamily> families,
        CancellationToken cancellationToken,
        IReadOnlyCollection<FinancialFact> imported = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var known = await Load(dbContext, issuerId, imported, cancellationToken);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        return await Write(
            dbContext,
            known,
            known.Standing.Where(row => families.Contains(row.Family)).ToList(),
            known
                .Verdicts.Where(pair => families.Contains(pair.Verdict.Family))
                .Select(pair => Decision(pair.Fact, pair.Verdict, now))
                .ToList(),
            now,
            cancellationToken
        );
    }

    /// <summary>
    /// Ends every standing decision of the given families and stores their counts as filed again; returns how many it
    /// ended. The ended decisions stay as history.
    /// </summary>
    /// <param name="imported">As for <see cref="Settle"/>.</param>
    public async Task<int> Undo(
        Guid issuerId,
        IReadOnlyCollection<ShareCountFamily> families,
        CancellationToken cancellationToken,
        IReadOnlyCollection<FinancialFact> imported = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var known = await Load(dbContext, issuerId, imported, cancellationToken);
        return await Write(
            dbContext,
            known,
            known.Standing.Where(row => families.Contains(row.Family)).ToList(),
            [],
            _timeProvider.GetUtcNow().UtcDateTime,
            cancellationToken
        );
    }

    // Corrected names the stored facts that hold this gate's own correction.
    private sealed record Known(
        Dictionary<FactKey, FinancialFact> Stored,
        HashSet<FactKey> Corrected,
        List<ShareCountScaleDecision> Standing,
        List<(FinancialFact Fact, ShareCountScaleVerdict Verdict)> Verdicts
    );

    private static async Task<Known> Load(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> imported,
        CancellationToken cancellationToken
    )
    {
        var tags = ShareCountScale.UsGaapTagsRead.Append(ShareCountScale.CoverCount).ToList();
        var concepts = await dbContext
            .Set<FinancialConcept>()
            .AsNoTracking()
            .Where(concept =>
                tags.Contains(concept.Tag)
                && (
                    concept.Taxonomy == FactTaxonomy.Dei
                        ? concept.Tag == ShareCountScale.CoverCount
                        : concept.Taxonomy == FactTaxonomy.UsGaap
                )
            )
            .ToDictionaryAsync(concept => concept.Id, concept => concept.Tag, cancellationToken);
        var conceptIds = concepts.Keys.ToList();
        var stored = await dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == issuerId
                && fact.DimensionsKey == ""
                && conceptIds.Contains(fact.FinancialConceptId)
                && BalanceSheetRefusalGate.JudgedSources.Contains(fact.Source)
            )
            .ToDictionaryAsync(FactKey.Of, cancellationToken);
        var standing = await dbContext
            .Set<ShareCountScaleDecision>()
            .AsNoTracking()
            .Where(row => row.EquityIssuerId == issuerId && row.EndedAt == null)
            .ToListAsync(cancellationToken);

        // A corrected or refused count is judged as filed, or its own correction would be its proof. This gate leaves its
        // correction without a precision, so a proven value with one, or one the import answers for, was filed.
        var fresh = (imported ?? []).Select(FactKey.Of).ToHashSet();
        var corrected = new HashSet<FactKey>();
        var filed = new Dictionary<FactKey, FinancialFact>(stored);
        foreach (var row in standing.Where(row => row.KnownUntil == null))
        {
            var fact = row.ToFiledFact();
            var key = FactKey.Of(fact);
            if (!stored.TryGetValue(key, out var current))
            {
                // Only a refusal removes a fact. A corrected one that is gone was withdrawn by an import.
                if (row.Outcome == ShareCountScaleOutcome.Refused)
                    filed[key] = fact;
            }
            else if (
                row.Outcome == ShareCountScaleOutcome.ReadAtProvenScale
                && current.Value == row.ProvenValue
                && current.Decimals == null
                && !fresh.Contains(key)
            )
            {
                corrected.Add(key);
                filed[key] = fact;
            }
            else if (HasLostPrecision(current, row))
            {
                filed[key] = current.Restamped(current.FiscalYear, current.FiscalPeriod);
                filed[key].Decimals = row.FiledDecimals;
            }
        }

        var byCount = new Dictionary<ShareCountFigure, FinancialFact>(
            ReferenceEqualityComparer.Instance
        );
        foreach (var fact in filed.Values)
            byCount[
                new ShareCountFigure(
                    concepts[fact.FinancialConceptId],
                    fact.Unit,
                    fact.PeriodType,
                    fact.PeriodStart,
                    fact.PeriodEnd,
                    fact.Value,
                    fact.Decimals,
                    fact.AccessionNumber,
                    fact.FiledDate,
                    IsAmendment: SecForms.Find(fact.Form)?.AmendmentOf != null
                )
            ] = fact;
        var presentedId = await dbContext
            .Set<EquityIssuerPresentation>()
            .Where(presented => presented.EquityIssuerId == issuerId)
            .Select(presented => (Guid?)presented.EquityListingId)
            .FirstOrDefaultAsync(cancellationToken);
        var splits = (
            await StockSplitQueries.ForIssuers(dbContext, [issuerId]).ToListAsync(cancellationToken)
        )
            .Where(split => split.Numerator > 0 && split.Denominator > 0)
            // Two listings can record the one split.
            .GroupBy(split => (split.EffectiveDate, Ratio: split.Numerator / split.Denominator))
            .Select(split => new ShareCountSplit(
                split.Key.EffectiveDate,
                split.Key.Ratio,
                InPrices: split.Any(row =>
                    row.EquityListingId != null
                    && row.EquityListingId == presentedId
                    && row.IsPriceAdjustmentApplied()
                )
            ))
            .ToList();
        var verdicts = ShareCountScale.Judge(
            new ShareCountEvidence(
                byCount.Keys,
                splits,
                await Filings(dbContext, issuerId, concepts, cancellationToken),
                await Closes(dbContext, issuerId, byCount.Keys, cancellationToken)
            )
        );
        return new Known(
            stored,
            corrected,
            standing,
            [.. verdicts.Select(verdict => (byCount[verdict.Count], verdict))]
        );
    }

    // Company Facts states no precision, so an import that puts the filed value back leaves it out.
    private static bool HasLostPrecision(FinancialFact stored, ShareCountScaleDecision decision) =>
        stored.Value == decision.FiledValue
        && stored.Decimals == null
        && decision.FiledDecimals != null;

    // Which filings were read with their dimensions, and which state a count or earnings per share for a class.
    private static async Task<List<ShareCountFiling>> Filings(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        Dictionary<Guid, string> concepts,
        CancellationToken cancellationToken
    )
    {
        var conceptIds = concepts
            .Where(concept => ShareCountScale.ClassTags.Contains(concept.Value))
            .Select(concept => concept.Key)
            .ToList();
        var axes = SharesOutstandingProvider.ClassOfStockAxes;
        var byClass = await dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == issuerId
                && fact.DimensionsKey != ""
                && conceptIds.Contains(fact.FinancialConceptId)
                && dbContext
                    .Set<FinancialDimensionSetMember>()
                    .Any(member =>
                        member.DimensionSetKey == fact.DimensionsKey && axes.Contains(member.Axis)
                    )
            )
            .Select(fact => new { fact.AccessionNumber, fact.FiledDate })
            .Distinct()
            .ToListAsync(cancellationToken);
        var read = await dbContext
            .Set<Document>()
            .Where(document =>
                document.EquityIssuerId == issuerId
                && document.AccessionNumber != null
                && document.XbrlStatus == XbrlCaptureStatus.Captured
                && document.XbrlFactsVersion > 0
            )
            .Select(document => new { document.AccessionNumber, document.ReportingDate })
            .Distinct()
            .ToListAsync(cancellationToken);
        return
        [
            .. read.Select(filing => new ShareCountFiling(
                filing.AccessionNumber,
                filing.ReportingDate,
                IsRead: true,
                StatesClasses: false
            )),
            .. byClass.Select(filing => new ShareCountFiling(
                filing.AccessionNumber,
                filing.FiledDate,
                IsRead: false,
                StatesClasses: true
            )),
        ];
    }

    // The closes of the issuer's presented listing, read only for an issuer that states repurchases.
    private static async Task<Func<DateOnly, DateOnly, decimal?>> Closes(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<ShareCountFigure> figures,
        CancellationToken cancellationToken
    )
    {
        var tags = ShareCountScale.CountTags(ShareCountFamily.Repurchased);
        var counts = figures.Where(figure => tags.Contains(figure.Tag)).ToList();
        if (counts.Count == 0)
            return null;
        var first = counts.Min(count => count.Start);
        var last = counts.Max(count => count.End);
        var bars = await dbContext
            .Set<EquityDailyStockPrice>()
            .Where(bar =>
                bar.Date >= first
                && bar.Date <= last
                && bar.Close > 0
                && dbContext
                    .Set<EquityIssuerPresentation>()
                    .Any(presented =>
                        presented.EquityIssuerId == issuerId
                        && presented.EquityListingId == bar.EquityListingId
                        // A US line stored before listings carried a currency has none.
                        && (
                            presented.Listing.TradingCurrency == PriceCurrency
                            || presented.Listing.TradingCurrency == null
                                && presented.Listing.MarketCountryCode == "US"
                        )
                    )
            )
            .Select(bar => new { bar.Date, bar.Close })
            .ToListAsync(cancellationToken);
        return (start, end) =>
        {
            var traded = bars.Where(bar => bar.Date >= start && bar.Date <= end)
                .Select(bar => bar.Close)
                .Order()
                .ToList();
            return traded.Count == 0 ? null : traded[traded.Count / 2];
        };
    }

    // Brings the store and the ledger to the decisions, in one transaction. A decision that reads the same as a standing
    // one is no new one.
    private async Task<int> Write(
        EquiblesFinancialDbContext dbContext,
        Known known,
        List<ShareCountScaleDecision> standing,
        List<ShareCountScaleDecision> decided,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var before = standing.ToDictionary(row => (Key(row), row.KnownFrom));
        var begun = 0;
        foreach (var decision in decided)
        {
            var key = (Key(decision), decision.KnownFrom);
            if (before.TryGetValue(key, out var old) && Same(old, decision))
            {
                before.Remove(key);
                continue;
            }
            dbContext.Add(decision);
            begun++;
        }

        var left = standing.Where(row => row.KnownUntil == null).ToDictionary(Key);
        // What stays as filed is restored with the decisions that are gone.
        foreach (
            var decision in decided.Where(row =>
                row.KnownUntil == null && row.Outcome != ShareCountScaleOutcome.AsFiled
            )
        )
        {
            left.Remove(Key(decision));
            await Store(dbContext, known, decision, cancellationToken);
        }
        foreach (var (key, old) in left)
        {
            if (known.Stored.TryGetValue(key, out var fact))
            {
                if (known.Corrected.Contains(key))
                {
                    fact.Value = old.FiledValue;
                    fact.Decimals = old.FiledDecimals;
                }
                else if (HasLostPrecision(fact, old))
                    fact.Decimals = old.FiledDecimals;
            }
            else if (old.Outcome == ShareCountScaleOutcome.Refused)
                dbContext.Add(
                    await WithLiveDocument(dbContext, old.ToFiledFact(), cancellationToken)
                );
        }

        var ended = before.Values.Select(row => row.Id).ToList();
        await dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                // Ended first: a fact holds one standing decision for a first day at a time.
                await dbContext
                    .Set<ShareCountScaleDecision>()
                    .Where(row => ended.Contains(row.Id))
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(row => row.EndedAt, now),
                        cancellationToken
                    );
                await dbContext.SaveChangesAsync(
                    acceptAllChangesOnSuccess: false,
                    cancellationToken
                );
                await transaction.CommitAsync(cancellationToken);
            });
        dbContext.ChangeTracker.AcceptAllChanges();
        if (begun + ended.Count > 0)
            _logger.LogWarning(
                "Share count scales of issuer {IssuerId}: {Begun} decisions begun, {Ended} ended",
                decided.Concat(standing).First().EquityIssuerId,
                begun,
                ended.Count
            );
        return begun + ended.Count;
    }

    private static async Task Store(
        EquiblesFinancialDbContext dbContext,
        Known known,
        ShareCountScaleDecision decision,
        CancellationToken cancellationToken
    )
    {
        if (!known.Stored.TryGetValue(Key(decision), out var fact))
        {
            // An earlier refusal removed it.
            if (decision.ProvenValue is { } proven)
            {
                fact = await WithLiveDocument(dbContext, decision.ToFiledFact(), cancellationToken);
                fact.Value = proven;
                fact.Decimals = null;
                dbContext.Add(fact);
            }
        }
        else if (decision.ProvenValue is not { } value)
            dbContext.Remove(fact);
        else
        {
            fact.Value = value;
            // The filed precision describes the filed figure; the ledger keeps it. Without one the value is known as ours.
            fact.Decimals = null;
        }
    }

    // A document deleted since is no longer a link the fact can keep.
    private static async Task<FinancialFact> WithLiveDocument(
        EquiblesFinancialDbContext dbContext,
        FinancialFact fact,
        CancellationToken cancellationToken
    )
    {
        if (
            fact.DocumentId is { } documentId
            && !await dbContext
                .Set<Document>()
                .AnyAsync(document => document.Id == documentId, cancellationToken)
        )
            fact.DocumentId = null;
        return fact;
    }

    private static FactKey Key(ShareCountScaleDecision decision) =>
        FactKey.Of(decision.ToFiledFact());

    private static bool Same(ShareCountScaleDecision old, ShareCountScaleDecision decision)
    {
        if (
            old.Outcome != decision.Outcome
            || old.Reason != decision.Reason
            || old.FiledValue != decision.FiledValue
            || old.FiledDecimals != decision.FiledDecimals
            || old.Factor != decision.Factor
            || old.KnownUntil != decision.KnownUntil
            || old.RuleVersion != decision.RuleVersion
        )
            return false;
        var (left, right) = (JsonNode.Parse(old.Evidence), JsonNode.Parse(decision.Evidence));
        var (before, after) = (TakeCloses(left), TakeCloses(right));
        return before.Count == after.Count
            && before.Zip(after).All(pair => IsSameClose(pair.First, pair.Second))
            && JsonNode.DeepEquals(left, right);
    }

    // The stored close and the splits taken out of it change together whenever the prices are adjusted for another split,
    // and the close on the filing's basis stays, but for a rounding step. So only that one is compared, and not to the cent.
    private static List<decimal?> TakeCloses(JsonNode evidence)
    {
        var closes = new List<decimal?>();
        foreach (var node in evidence["supportingPrices"].AsArray().Prepend(evidence["guard"]))
        {
            var reading = node.AsObject();
            closes.Add(reading["close"]?.GetValue<decimal>());
            reading.Remove("close");
            reading.Remove("storedClose");
            reading.Remove("takenOut");
        }
        return closes;
    }

    private static bool IsSameClose(decimal? was, decimal? now) =>
        was == now
        || was != null && now != null && Math.Abs(was.Value - now.Value) <= MostCloseDrift * now;

    private static ShareCountScaleDecision Decision(
        FinancialFact fact,
        ShareCountScaleVerdict verdict,
        DateTime now
    ) =>
        new()
        {
            EquityIssuerId = fact.EquityIssuerId,
            FinancialConceptId = fact.FinancialConceptId,
            DocumentId = fact.DocumentId,
            Unit = fact.Unit,
            PeriodType = fact.PeriodType,
            PeriodStart = fact.PeriodStart,
            PeriodEnd = fact.PeriodEnd,
            FiledValue = fact.Value,
            FiledDecimals = fact.Decimals,
            FiscalYear = fact.FiscalYear,
            FiscalPeriod = fact.FiscalPeriod,
            Form = fact.Form,
            FiledDate = fact.FiledDate,
            AccessionNumber = fact.AccessionNumber,
            Frame = fact.Frame,
            DimensionsKey = fact.DimensionsKey,
            Source = fact.Source,
            Family = verdict.Family,
            Outcome = verdict.Outcome,
            Reason = verdict.Reason,
            Factor = verdict.Factor,
            ProvenValue = verdict.Proven,
            Evidence = JsonSerializer.Serialize(
                new
                {
                    Guard = Describe(verdict.Guard),
                    Proofs = verdict.Proofs.Select(proof => new
                    {
                        Kind = proof.Kind.ToString(),
                        proof.Factor,
                        proof.InOwnFiling,
                        Figures = proof.Figures.Select(Describe),
                        Checked = proof.Checked.Select(Describe),
                        Filings = proof.Filings.Select(filing => new
                        {
                            filing.Accession,
                            Filed = Day(filing.Filed),
                            filing.IsRead,
                            filing.StatesClasses,
                        }),
                    }),
                    ForFiled = verdict.ForFiled.Select(Describe),
                    AddingUp = verdict.AddingUp.Select(Describe),
                    SupportingPrices = verdict.SupportingPrices.Select(Describe),
                    Splits = verdict.Splits.Select(split => new
                    {
                        Effective = Day(split.Effective),
                        split.Ratio,
                    }),
                },
                EvidenceJson
            ),
            RuleVersion = ShareCountScale.Version,
            KnownFrom = verdict.KnownFrom,
            KnownUntil = verdict.KnownUntil,
            DecidedAt = now,
        };

    private static object Describe(ShareCountFigure figure) =>
        new
        {
            figure.Accession,
            Filed = Day(figure.Filed),
            figure.Tag,
            figure.Unit,
            Start = Day(figure.Start),
            End = Day(figure.End),
            figure.Value,
            figure.Decimals,
        };

    private static object Describe(ShareCountScaleGuardReading reading) =>
        new
        {
            Says = reading.Says.ToString(),
            reading.StoredClose,
            TakenOut = reading.TakenOut.Select(Describe),
            reading.Close,
            Figures = reading.Figures.Select(Describe),
            ChosenFrom = reading.ChosenFrom.Select(Line),
        };

    private static object Describe(ShareCountSplit split) =>
        new { Effective = Day(split.Effective), split.Ratio };

    // There can be hundreds of these, so each is one line: accession, filed, tag, unit, period, value and precision.
    private static string Line(ShareCountFigure figure) =>
        FormattableString.Invariant(
            $"{figure.Accession} {Day(figure.Filed)} {figure.Tag} {figure.Unit} {Day(figure.Start)}/{Day(figure.End)} {figure.Value} {figure.Decimals}"
        );

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd");
}
