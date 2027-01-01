using System.Text.Json;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>The ownership evidence a stored statement needs to remain readable.</summary>
public sealed class ReportedStatementOwnership
{
    // A render can establish that a filing is shared before its cover establishes whose figures it holds.
    public const string AwaitingCover = "waiting";
    private const string FilerKey = "2:filer:";
    private const string MemberKey = "2:member:";
    public Document Document { get; init; }
    public bool RequiresProof { get; init; }
    public FilingRegistrantRole Role { get; init; }
    public string Member { get; init; }
    public string Key { get; init; }
    public bool HasLegacyRows { get; init; }

    internal static IQueryable<ReportedStatementOwnership> Read(
        EquiblesFinancialDbContext db,
        IQueryable<Document> documents
    )
    {
        var covers = db.Set<IssuerCoverStatement>();
        var stored = db.Set<ReportedFinancialStatement>();
        // The partial index holds only the legacy payloads that captured SEC entity handles.
        // Use the literal predicate so prepared plans can use it without scanning ordinary payloads.
        IQueryable<ReportedFinancialStatement> legacyShared = db.Database.IsNpgsql()
            ? stored.FromSqlRaw(
                """SELECT * FROM "ReportedFinancialStatement" WHERE """
                    + ReportedFinancialStatement.LegacyEntityHeadingPredicate
            )
            : stored.Where(row => row.OwnershipKey == null && HasEntityHeading(row.Payload));
        var legacyDocuments = legacyShared.Select(row => row.DocumentId);
        var archive = db.Set<SecArchiveDocument>();
        var live = db.Set<Document>().Where(copy => !archive.Any(row => row.DocumentId == copy.Id));
        var parties = db.Set<SecSubmissionParty>()
            .Where(row => row.Role == SecSubmissionPartyRole.Filer);
        return from document in documents
            join statement in covers on document.Id equals statement.DocumentId into coverRows
            from cover in coverRows.DefaultIfEmpty()
            let domestic = document.DocumentType == DocumentType.TenK
                || document.DocumentType == DocumentType.TenKa
                || document.DocumentType == DocumentType.TenQ
                || document.DocumentType == DocumentType.TenQa
            let role = cover == null ? FilingRegistrantRole.NotEvaluated : cover.RegistrantRole
            let member = cover == null ? null : cover.RegistrantMember
            let hasAccession = document.AccessionNumber != null && document.AccessionNumber != ""
            let knownShared = hasAccession
                && (
                    live.Any(copy =>
                        copy.AccessionNumber != null
                        && copy.AccessionNumber == document.AccessionNumber
                        && copy.EquityIssuerId != document.EquityIssuerId
                    )
                    || parties.Any(first =>
                        first.AccessionNumber == document.AccessionNumber
                        && parties.Any(second =>
                            second.AccessionNumber == first.AccessionNumber
                            && second.Cik != first.Cik
                        )
                    )
                )
            let key = document.XbrlContentId == null ? null
            : role == FilingRegistrantRole.Filer
                ? FilerKey + document.XbrlContentId.Value.ToString()
            : role == FilingRegistrantRole.CoRegistrant && member != null && member != ""
                ? MemberKey + member + ":" + document.XbrlContentId.Value.ToString()
            : null
            select new ReportedStatementOwnership
            {
                Document = document,
                RequiresProof =
                    domestic
                    && (
                        document.ReportedStatementsOwnershipKey != null
                        || role == FilingRegistrantRole.CoRegistrant
                        || role == FilingRegistrantRole.Unresolved
                        || knownShared
                        || legacyDocuments.Contains(document.Id)
                    ),
                Role = role,
                Member = member,
                Key = key,
                HasLegacyRows = stored.Any(row =>
                    row.DocumentId == document.Id && row.OwnershipKey != key
                ),
            };
    }

    private static bool HasEntityHeading(string payload)
    {
        if (string.IsNullOrEmpty(payload))
            return false;
        try
        {
            using var json = JsonDocument.Parse(payload);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("Rows", out var rows)
                && rows.ValueKind == JsonValueKind.Array
                && rows.EnumerateArray().Any(IsLegacyEntityHeading);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsLegacyEntityHeading(JsonElement row)
    {
        try
        {
            return row.ValueKind == JsonValueKind.Object
                && row.TryGetProperty("PresentationContext", out var context)
                && context.ValueKind == JsonValueKind.String
                && context
                    .GetString()
                    .StartsWith(
                        ReportedStatementRow.LegalEntityReferencePrefix,
                        StringComparison.Ordinal
                    );
        }
        catch (InvalidOperationException)
        {
            // JsonDocument defers decoding escaped strings until GetString.
            return false;
        }
    }

    // A successful parse can leave no income statement. Once ownership and the parse are
    // current, bank revenue can use the filed tags unless other evidence rules them out.
    internal static IQueryable<Document> AwaitingCurrentStatement(
        IQueryable<ReportedStatementOwnership> tracked
    ) =>
        tracked
            .Where(state =>
                state.Key == null
                || state.Document.ReportedStatementsOwnershipKey != state.Key
                || state.Document.ReportedStatementsParseVersion
                    < Document.ReportedStatementsParserVersion
                || state.Document.ReportedStatementsParseAttempts != 0
                || state.HasLegacyRows
            )
            .Select(state => state.Document);

    internal static IQueryable<ReportedFinancialStatement> Readable(
        EquiblesFinancialDbContext db,
        IQueryable<ReportedFinancialStatement> statements
    )
    {
        var shared = Read(db, db.Set<Document>()).Where(ownership => ownership.RequiresProof);
        return statements.Where(statement =>
            !shared.Any(ownership =>
                ownership.Document.Id == statement.DocumentId
                && (
                    ownership.Key == null
                    || statement.OwnershipKey != ownership.Key
                    || ownership.Document.ReportedStatementsOwnershipKey != ownership.Key
                    || ownership.Document.ReportedStatementsParseVersion
                        < Document.ReportedStatementsParserVersion
                    || ownership.Document.ReportedStatementsParseAttempts != 0
                )
            )
        );
    }
}
