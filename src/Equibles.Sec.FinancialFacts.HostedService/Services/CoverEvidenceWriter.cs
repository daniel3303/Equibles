using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Extensions;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Stores what one filing's cover proves (<see cref="IssuerCoverEvidence"/>). Which rows a registrant's copy keeps is
/// read from the cover alone, never from SEC's current ticker directory as the latest-symbol rows are, so the same
/// filing always gives the same rows whatever was read before it.
/// </summary>
/// <remarks>
/// Every change holds the document's row, which a recapture must update, and applies to the capture that row names at
/// that moment. So readers of one filing follow each other, and a read of a capture that has since been replaced or
/// removed changes nothing.
/// </remarks>
internal sealed class CoverEvidenceWriter(EquiblesFinancialDbContext dbContext)
{
    /// <summary>
    /// The version of what a cover reading stores. It is separate from
    /// <see cref="XbrlFactExtractionService.CurrentVersion"/>, so raising it re-reads covers without extracting facts
    /// again, and a new facts version re-reads no cover.
    /// </summary>
    // Version 2: a title is the one the latest-symbol reader finds, words around the tag included, and one whose
    // continuations lead nowhere is in conflict. Version 1 could keep its first words as the whole title.
    public const int ReaderVersion = 2;

    private readonly IssuerCoverEvidenceRepository _repository = new(dbContext);

    /// <summary>The columns of a document that decide what may be stored for it.</summary>
    private sealed class Source
    {
        public Guid EquityIssuerId { get; init; }
        public string AccessionNumber { get; init; }
        public DocumentType Form { get; init; }
        public DateOnly FiledDate { get; init; }
        public XbrlCaptureStatus Status { get; init; }
        public XbrlType? Type { get; init; }
        public Guid? XbrlContentId { get; init; }
        public long? Size { get; init; }

        // What CoverEvidenceReplay.Openable selects.
        public bool IsReadable =>
            Status == XbrlCaptureStatus.Captured
            && XbrlContentId != null
            && AccessionNumber != null
            && (Type is null or XbrlType.InlineIxbrl)
            && (Size is null or <= XbrlFilingRead.MaxParseableEnvelopeBytes);
    }

    /// <summary>
    /// Replaces the document's rows with this reading of <c>document.XbrlContentId</c>. An unchanged reading writes
    /// nothing, and neither does one that is late or by an older reader than the stored rows. A cover that states
    /// nothing leaves a row only where one is expected or an earlier reading left one.
    /// </summary>
    public async Task Write(
        Document document,
        InlineXbrlParseResult cover,
        CancellationToken cancellationToken
    )
    {
        if (
            cover.CoverRegistrations.Count == 0
            && cover.CoverShareCounts.Count == 0
            && !CoverEvidenceReplay.Forms.Contains(document.DocumentType)
            && !await _repository.GetByDocumentId(document.Id).AnyAsync(cancellationToken)
        )
            return;

        // A set never changes for its key, so it needs no lock and never waits for one while holding the document.
        await new FinancialDimensionSetWriter(
            new FinancialDimensionSetRepository(dbContext)
        ).AddMissing(StoredDimensions(cover), cancellationToken);

        await Exclusively(
            document.Id,
            async source =>
            {
                if (
                    !source.IsReadable
                    || source.XbrlContentId is not { } capture
                    || capture != document.XbrlContentId
                )
                    return;
                var evidence = await _repository
                    .GetByDocumentId(document.Id)
                    .Include(row => row.Registrations)
                    .Include(row => row.ShareCounts)
                    .SingleOrDefaultAsync(cancellationToken);
                if (evidence?.ReaderVersion > ReaderVersion && evidence.XbrlContentId == capture)
                    return;
                // Only its CIKs decide; loading the company would bring its securities and listings along.
                var issuer =
                    await dbContext
                        .Set<EquityIssuer>()
                        .AsNoTracking()
                        .Where(row => row.Id == source.EquityIssuerId)
                        .Select(row => new { row.Cik, row.SecondaryCiks })
                        .SingleOrDefaultAsync(cancellationToken)
                    ?? throw new InvalidOperationException(
                        "The filing's native issuer is missing."
                    );
                var ciks = new EquityIssuer
                {
                    Cik = issuer.Cik,
                    SecondaryCiks = issuer.SecondaryCiks,
                };
                evidence ??= _repository.Add(new IssuerCoverEvidence { DocumentId = document.Id });
                evidence.XbrlContentId = capture;
                evidence.EquityIssuerId = source.EquityIssuerId;
                evidence.AccessionNumber = source.AccessionNumber;
                evidence.Form = source.Form;
                evidence.FiledDate = source.FiledDate;
                evidence.ReaderVersion = ReaderVersion;
                evidence.AttemptVersion = ReaderVersion;
                evidence.Attempts = 0;
                Replace(
                    evidence.Id,
                    evidence.Registrations,
                    Own(cover.CoverRegistrations, row => row.Context, Build, ciks)
                );
                Replace(
                    evidence.Id,
                    evidence.ShareCounts,
                    Own(cover.CoverShareCounts, row => row.Context, Build, ciks)
                );
                await _repository.SaveChanges();
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Removes rows the document's current capture cannot be the source of: there is none, it is no inline document
    /// or it is above the parse ceiling. <paramref name="refusedCapture"/> is a capture the caller found unreadable
    /// by opening it, and null when it opened none.
    /// </summary>
    public async Task WithdrawUnreadable(
        Guid documentId,
        Guid? refusedCapture,
        CancellationToken cancellationToken
    )
    {
        if (!await _repository.GetByDocumentId(documentId).AnyAsync(cancellationToken))
            return;
        await Exclusively(
            documentId,
            source =>
                _repository
                    .GetByDocumentId(documentId)
                    .Where(row =>
                        !source.IsReadable
                        || row.XbrlContentId != source.XbrlContentId
                        || row.XbrlContentId == refusedCapture
                    )
                    .ExecuteDeleteAsync(cancellationToken),
            cancellationToken
        );
    }

    /// <summary>
    /// Counts a replay's try at the document before it is opened. False when there is nothing to try: the filing was
    /// read, or tried since <paramref name="passStartedAt"/>, by this or another worker, or its tries are spent.
    /// </summary>
    /// <remarks>One statement over the document's own columns, so a document that cannot be loaded is counted too.</remarks>
    public async Task<bool> BeginAttempt(
        Guid documentId,
        DateTime passStartedAt,
        CancellationToken cancellationToken
    ) =>
        await dbContext.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "IssuerCoverEvidence" AS stored ("Id", "EquityIssuerId", "DocumentId", "XbrlContentId",
                "AccessionNumber", "Form", "FiledDate", "ReaderVersion", "Attempts", "AttemptVersion", "AttemptedAt")
            SELECT {Guid.NewGuid()}, d."EquityIssuerId", d."Id", d."XbrlContentId",
                d."AccessionNumber", d."DocumentType", d."ReportingDate", 0, 1, {ReaderVersion}, {DateTime.UtcNow}
            FROM "Document" d
            WHERE d."Id" = {documentId} AND d."XbrlStatus" = {(int)XbrlCaptureStatus.Captured}
                AND d."XbrlContentId" IS NOT NULL AND d."AccessionNumber" IS NOT NULL
            FOR NO KEY UPDATE OF d
            ON CONFLICT ("DocumentId") DO UPDATE SET
                "Attempts" = CASE WHEN stored."AttemptVersion" < {ReaderVersion} THEN 1 ELSE stored."Attempts" + 1 END,
                "AttemptVersion" = {ReaderVersion},
                "AttemptedAt" = EXCLUDED."AttemptedAt"
            WHERE stored."XbrlContentId" = EXCLUDED."XbrlContentId"
                AND stored."ReaderVersion" < {ReaderVersion}
                AND (stored."AttemptedAt" IS NULL OR stored."AttemptedAt" < {passStartedAt})
                AND (stored."AttemptVersion" < {ReaderVersion} OR stored."Attempts" < {Document.MaxXbrlFactsAttempts})
            """,
            cancellationToken
        ) == 1;

    // FOR NO KEY UPDATE keeps out another writer and a recapture, and lets rows that refer to the document be stored.
    private Task Exclusively(
        Guid documentId,
        Func<Source, Task> change,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                await dbContext.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM "Document" WHERE "Id" = {documentId} FOR NO KEY UPDATE""",
                    cancellationToken
                );
                // Read once the lock is held: a recapture it waited for has committed by now.
                var source = await dbContext
                    .Set<Document>()
                    .AsNoTracking()
                    .Where(row => row.Id == documentId)
                    .Select(row => new Source
                    {
                        EquityIssuerId = row.EquityIssuerId,
                        AccessionNumber = row.AccessionNumber,
                        Form = row.DocumentType,
                        FiledDate = row.ReportingDate,
                        XbrlContentId = row.XbrlContentId,
                        Status = row.XbrlStatus,
                        Type = row.XbrlType,
                        Size = row.XbrlUncompressedSize,
                    })
                    .SingleOrDefaultAsync(cancellationToken);
                if (source != null)
                    await change(source);
                await transaction.CommitAsync(cancellationToken);
            });

    // Rows keep their identity by place on the cover, so a second reading of the same cover changes nothing.
    private void Replace<TRow>(Guid evidenceId, List<TRow> stored, List<TRow> read)
        where TRow : IssuerCoverStatementRow
    {
        var storedByNumber = stored.ToDictionary(row => row.RowNumber);
        var numbers = read.Select(row => row.RowNumber).ToHashSet();
        dbContext.RemoveRange(stored.Where(row => !numbers.Contains(row.RowNumber)).ToList());
        foreach (var row in read)
        {
            row.IssuerCoverEvidenceId = evidenceId;
            if (storedByNumber.TryGetValue(row.RowNumber, out var existing))
            {
                row.Id = existing.Id;
                dbContext.Entry(existing).CurrentValues.SetValues(row);
            }
            else
                dbContext.Add(row);
        }
    }

    // A row the cover gives to another registrant is that registrant's copy's. One it leaves open stays on every copy.
    private static List<TRow> Own<TParsed, TRow>(
        List<TParsed> statements,
        Func<TParsed, ParsedCoverContext> contextOf,
        Func<TParsed, int, TRow> build,
        EquityIssuer issuer
    ) =>
        statements
            .Select((statement, index) => (Context: contextOf(statement), statement, index))
            .Where(row =>
                row.Context.RegistrantEvidence switch
                {
                    CoverRegistrantEvidence.Stated => XbrlFactExtractionService.FilesForIssuer(
                        row.Context.RegistrantCik,
                        issuer
                    ),
                    CoverRegistrantEvidence.SoleCoRegistrant =>
                        !XbrlFactExtractionService.FilesForIssuer(row.Context.FilerCik, issuer),
                    _ => true,
                }
            )
            .Select(row => build(row.statement, row.index))
            .ToList();

    private static IssuerCoverRegistration Build(ParsedCoverRegistration registration, int index) =>
        Describe(
            new IssuerCoverRegistration
            {
                Title = registration.Title.TruncateToFit(500),
                TradingSymbol = XbrlFactExtractionService.NormalizeTradingSymbol(
                    registration.TradingSymbol
                ),
                FiledTradingSymbol = registration.TradingSymbol.TruncateToFit(100),
                ExchangeName = registration.ExchangeName.TruncateToFit(100),
            },
            registration.Context,
            registration.Conflicts,
            index
        );

    private static IssuerCoverShareCount Build(ParsedCoverShareCount count, int index) =>
        Describe(
            new IssuerCoverShareCount
            {
                Value = count.Value,
                Unit = count.Unit,
                Decimals = count.Decimals,
                AsOfDate = count.Context.IsInstant ? count.Context.PeriodEnd : null,
            },
            count.Context,
            count.Conflicts,
            index
        );

    private static TRow Describe<TRow>(
        TRow row,
        ParsedCoverContext context,
        CoverFieldConflict conflicts,
        int index
    )
        where TRow : IssuerCoverStatementRow
    {
        row.RowNumber = index + 1;
        row.ContextId = Fits(context.ContextId, IssuerCoverStatementRow.ContextIdMaxLength);
        row.PeriodStart = context.PeriodStart;
        row.PeriodEnd = context.PeriodEnd;
        row.DimensionsKey = AreStorable(context.Dimensions)
            ? XbrlDimensionsKey.Compute(context.Dimensions)
            : null;
        // A name too long for its column is no proof: cut short, it could name another class.
        var isStated =
            context.ClassEvidence == CoverClassEvidence.Stated && AreStorable(context.Dimensions);
        row.ClassEvidence =
            context.ClassEvidence == CoverClassEvidence.Stated && !isStated
                ? CoverClassEvidence.Unresolved
                : context.ClassEvidence;
        row.ClassAxis = isStated ? context.ClassAxis : null;
        row.ClassMember = isStated ? context.ClassMember : null;
        row.RegistrantEvidence = context.RegistrantEvidence;
        row.RegistrantCik = context.RegistrantCik;
        row.FilerCik = context.FilerCik;
        row.LegalEntityMember = Fits(
            context.LegalEntityMember,
            IssuerCoverStatementRow.QNameMaxLength
        );
        row.Conflicts = conflicts;
        return row;
    }

    private static Dictionary<string, List<ParsedXbrlDimension>> StoredDimensions(
        InlineXbrlParseResult cover
    ) =>
        cover
            .CoverRegistrations.Select(registration => registration.Context.Dimensions)
            .Concat(cover.CoverShareCounts.Select(count => count.Context.Dimensions))
            .Where(AreStorable)
            .DistinctBy(XbrlDimensionsKey.Compute)
            .ToDictionary(XbrlDimensionsKey.Compute);

    private static bool AreStorable(List<ParsedXbrlDimension> dimensions) =>
        dimensions != null
        && dimensions.All(dimension =>
            dimension.Axis.Length <= IssuerCoverStatementRow.QNameMaxLength
            && dimension.Member.Length <= IssuerCoverStatementRow.QNameMaxLength
        );

    private static string Fits(string value, int maxLength) =>
        value?.Length <= maxLength ? value : null;
}
