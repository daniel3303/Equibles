using System.Text.Json;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

internal sealed class FilingPresentationWriter(
    EquiblesFinancialDbContext dbContext,
    TimeProvider time
)
{
    internal const int RuleVersion = 2;

    private static readonly JsonSerializerOptions EvidenceFormat = new(JsonSerializerDefaults.Web);

    private static bool IsSettled(FilingPresentationCheck check, Guid capture, int ruleVersion) =>
        check?.XbrlContentId == capture
        && (
            check.RuleVersion > ruleVersion
            || (
                check.RuleVersion == ruleVersion
                && check.Reason != FilingPresentationReason.ReadFailed
            )
        );

    // Spend the try before opening the blob. A worker lost during parsing leaves the previous
    // completed verdict and evidence intact, but a restart cannot keep retrying the same capture.
    public async Task<int> ClaimReplay(
        Guid documentId,
        Guid capture,
        int ruleVersion,
        CancellationToken token
    )
    {
        var now = time.GetUtcNow().UtcDateTime;
        var retryBefore = now - FilingPresentationReplay.RetryInterval;
        var attempts = await dbContext
            .Database.SqlQuery<int>(
                $"""
                WITH claim AS (
                    INSERT INTO "FilingPresentationCheck" AS stored
                        ("DocumentId", "XbrlContentId", "RuleVersion", "Verdict", "Reason", "Attempts",
                         "AttemptRuleVersion", "AttemptXbrlContentId", "AttemptedAt", "JudgedAt",
                         "FactsJudged", "LabelsMatched", "DirectConflicts", "PropagatedWithheld", "SuspectedCount")
                    SELECT d."Id", {capture}, 0, {nameof(FilingPresentationVerdict.NotJudged)},
                        {nameof(
                    FilingPresentationReason.ReadFailed
                )}, 1, {ruleVersion}, {capture}, {now}, {now},
                        0, 0, 0, 0, 0
                    FROM "Document" d
                    WHERE d."Id" = {documentId}
                        AND d."XbrlContentId" = {capture}
                        AND d."XbrlStatus" = {(int)XbrlCaptureStatus.Captured}
                        AND (d."XbrlType" IS NULL OR d."XbrlType" = {(int)XbrlType.InlineIxbrl})
                    FOR NO KEY UPDATE OF d
                    ON CONFLICT ("DocumentId") DO UPDATE SET
                        "Attempts" = CASE WHEN stored."AttemptXbrlContentId" = {capture}
                            AND stored."AttemptRuleVersion" = {ruleVersion}
                            THEN stored."Attempts" + 1 ELSE 1 END,
                        "AttemptRuleVersion" = {ruleVersion},
                        "AttemptXbrlContentId" = {capture},
                        "AttemptedAt" = {now}
                    WHERE (stored."XbrlContentId" <> {capture} OR stored."RuleVersion" < {ruleVersion}
                            OR (stored."RuleVersion" = {ruleVersion} AND stored."Reason" = {nameof(
                    FilingPresentationReason.ReadFailed
                )}))
                        AND (stored."AttemptXbrlContentId" IS DISTINCT FROM {capture}
                            OR stored."AttemptRuleVersion" < {ruleVersion}
                            OR (stored."AttemptRuleVersion" = {ruleVersion}
                                AND stored."Attempts" < {FilingPresentationCheck.MaxAttempts}
                                AND stored."AttemptedAt" <= {retryBefore}))
                    RETURNING "Attempts"
                )
                SELECT "Attempts" AS "Value" FROM claim
                """
            )
            .ToListAsync(token);
        return attempts.SingleOrDefault();
    }

    public Task<bool> Write(
        Document document,
        InlinePresentationReading reading,
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<(FactTaxonomy, string), Guid> conceptIds,
        CancellationToken token,
        int replayAttempt = 0,
        FilingPresentationReason? failure = null,
        int ruleVersion = RuleVersion,
        bool captureAlreadyLocked = false
    ) =>
        dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(token);
                // Recapture and competing replays serialize on the same row, including the first check.
                if (!captureAlreadyLocked)
                    await dbContext.Database.ExecuteSqlAsync(
                        $"""SELECT 1 FROM "Document" WHERE "Id" = {document.Id} FOR NO KEY UPDATE""",
                        token
                    );
                if (
                    document.XbrlContentId is not { } capture
                    || !await dbContext
                        .Set<Document>()
                        .AnyAsync(
                            row =>
                                row.Id == document.Id
                                && row.EquityIssuerId == document.EquityIssuerId
                                && row.AccessionNumber == document.AccessionNumber
                                && row.XbrlStatus == XbrlCaptureStatus.Captured
                                && row.XbrlContentId == capture
                                && (row.XbrlType == null || row.XbrlType == XbrlType.InlineIxbrl),
                            token
                        )
                )
                    return false;

                var checks = dbContext.Set<FilingPresentationCheck>();
                var check = await checks.SingleOrDefaultAsync(
                    row => row.DocumentId == document.Id,
                    token
                );
                var newCheck = check == null;
                var sameCapture = check?.XbrlContentId == capture;
                if (
                    replayAttempt > 0
                    && (
                        IsSettled(check, capture, ruleVersion)
                        || check?.AttemptXbrlContentId != capture
                        || check.AttemptRuleVersion != ruleVersion
                        || check.Attempts != replayAttempt
                    )
                )
                    return false;
                if (sameCapture && check.RuleVersion > ruleVersion)
                    return true;

                var detectedAt = time.GetUtcNow().UtcDateTime;
                var rows = BuildConflicts(
                    document,
                    capture,
                    reading,
                    facts,
                    conceptIds,
                    ruleVersion,
                    detectedAt
                );
                check ??= new FilingPresentationCheck { DocumentId = document.Id };
                if (
                    replayAttempt == 0
                    && (
                        check.AttemptXbrlContentId != capture
                        || check.AttemptRuleVersion <= ruleVersion
                    )
                )
                {
                    check.Attempts =
                        check.AttemptXbrlContentId == capture
                        && check.AttemptRuleVersion == ruleVersion
                            ? Math.Min(check.Attempts + 1, FilingPresentationCheck.MaxAttempts)
                            : 1;
                    check.AttemptRuleVersion = ruleVersion;
                    check.AttemptXbrlContentId = capture;
                    check.AttemptedAt = detectedAt;
                }
                check.XbrlContentId = capture;
                check.RuleVersion = ruleVersion;
                check.JudgedAt = detectedAt;
                check.Verdict =
                    rows.Count != 0 ? FilingPresentationVerdict.Conflicted
                    : reading.FactsJudged > 0 ? FilingPresentationVerdict.Clean
                    : FilingPresentationVerdict.NotJudged;
                check.Reason =
                    failure
                    ?? (reading.FactsJudged == 0 ? FilingPresentationReason.NoEligibleFacts : null);
                check.FactsJudged = reading.FactsJudged;
                check.LabelsMatched = reading.LabelsMatched;
                check.DirectConflicts = rows.Count(row =>
                    row.Kind == FactPresentationConflictKind.DirectCycle
                );
                check.PropagatedWithheld = rows.Count(row =>
                    row.Kind == FactPresentationConflictKind.PropagatedUnverified
                );
                check.SuspectedCount = reading.SuspectedCount;

                try
                {
                    await dbContext
                        .Set<FactPresentationConflict>()
                        .Where(row => row.DocumentId == document.Id)
                        .ExecuteDeleteAsync(token);
                    if (newCheck)
                        checks.Add(check);
                    dbContext.AddRange(rows);
                    await dbContext.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);
                    return true;
                }
                finally
                {
                    // A retried transaction must load the old check and re-add the replacement rows.
                    dbContext.Entry(check).State = EntityState.Detached;
                    foreach (var row in rows)
                        dbContext.Entry(row).State = EntityState.Detached;
                }
            });

    private static List<FactPresentationConflict> BuildConflicts(
        Document document,
        Guid capture,
        InlinePresentationReading reading,
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<(FactTaxonomy, string), Guid> conceptIds,
        int ruleVersion,
        DateTime detectedAt
    )
    {
        if (reading.Conflicts.Count == 0 || facts.Count == 0)
            return [];

        var filed = facts.ToDictionary(FactKey.Of);
        var conflicts = new List<FactPresentationConflict>();
        foreach (var conflict in reading.Conflicts)
        {
            var parsed = conflict.Fact;
            if (
                !XbrlFactExtractionService.TryResolveConcept(parsed, out var taxonomy, out var tag)
                || !conceptIds.TryGetValue((taxonomy, tag), out var concept)
                || !filed.TryGetValue(
                    new FactKey(
                        document.EquityIssuerId,
                        concept,
                        parsed.Unit,
                        parsed.PeriodStart,
                        parsed.PeriodEnd,
                        document.AccessionNumber,
                        XbrlDimensionsKey.Compute(parsed.Dimensions)
                    ),
                    out var fact
                )
            )
                continue;

            var matching = conflict.Evidence.Occurrences.FirstOrDefault(row =>
                row.Value == fact.Value
                && (
                    conflict.Status != FactPresentationConflictStatus.Presented
                    || row.ProvenPresentedMember == conflict.PresentedMember
                )
            );
            var valueMismatch =
                matching == null && conflict.Status == FactPresentationConflictStatus.Presented;
            var occurrence =
                matching ?? conflict.Evidence.Occurrences.First(row => row.Value == parsed.Value);
            conflicts.Add(
                new FactPresentationConflict
                {
                    Id = Guid.NewGuid(),
                    DocumentId = document.Id,
                    XbrlContentId = capture,
                    EquityIssuerId = fact.EquityIssuerId,
                    FinancialConceptId = fact.FinancialConceptId,
                    Unit = fact.Unit,
                    PeriodStart = fact.PeriodStart,
                    PeriodEnd = fact.PeriodEnd,
                    AccessionNumber = fact.AccessionNumber,
                    DimensionsKey = fact.DimensionsKey,
                    Axis = conflict.Axis,
                    ContextId = occurrence.ContextId,
                    FiledMember = conflict.FiledMember,
                    PresentedMember = valueMismatch ? null : conflict.PresentedMember,
                    PresentedLabel = conflict.PresentedLabel,
                    FiledValue = fact.Value,
                    Kind = valueMismatch
                        ? FactPresentationConflictKind.ContradictoryOccurrences
                        : conflict.Kind,
                    Status = valueMismatch
                        ? FactPresentationConflictStatus.Withheld
                        : conflict.Status,
                    Reason = valueMismatch
                        ? FactPresentationConflictReason.PersistedValueMismatch
                        : conflict.Reason,
                    RuleVersion = ruleVersion,
                    DetectedAt = detectedAt,
                    Evidence = JsonSerializer.Serialize(
                        conflict.Evidence with
                        {
                            PersistedValue = fact.Value,
                        },
                        EvidenceFormat
                    ),
                }
            );
        }
        return conflicts;
    }
}
