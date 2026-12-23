using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.CommonStocks.BusinessLogic.IdentityEvidence;

/// <summary>
/// The one writer of identity evidence. Each attempt is stored in a context and a transaction of
/// its own, so it stands whatever the caller's own write does and never touches the caller's
/// tracked rows. Rows the columns cannot hold are refused as
/// <see cref="IdentityCaptureFailure.NotStorable"/> and the attempt is still stored, so only a
/// database that cannot be written loses one. It throws then: a caller whose main work must go on
/// isolates the call.
/// </summary>
[Service(ServiceLifetime.Singleton)]
public class IdentityCaptureRecorder(IServiceScopeFactory scopeFactory)
{
    public async Task<IdentityCapture> Record(
        IdentityCaptureAttempt attempt,
        CancellationToken cancellationToken = default
    )
    {
        var accepted = attempt.Outcome == IdentityCaptureOutcome.Accepted;
        if (!accepted && attempt.Statements.Count > 0)
            throw new ArgumentException(
                $"A capture that ended {attempt.Outcome} states no evidence.",
                nameof(attempt)
            );

        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        if (!IsStorable(dbContext, attempt.Statements))
            attempt = attempt with
            {
                Outcome = IdentityCaptureOutcome.Refused,
                Failure = new IdentityCaptureFailure(IdentityCaptureFailure.NotStorable),
                Statements = [],
            };

        // One row per distinct statement, in one order for every writer, so two recorders that
        // insert the same new rows wait for each other instead of deadlocking.
        var rows = attempt
            .Statements.Select(statement => (Hash: ContentHash(statement), Statement: statement))
            .DistinctBy(row => row.Hash)
            .OrderBy(row => row.Hash, StringComparer.Ordinal)
            .ToList();

        return await dbContext
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(token => Store(dbContext, attempt, rows, token), cancellationToken);
    }

    private static async Task<IdentityCapture> Store(
        EquiblesFinancialDbContext dbContext,
        IdentityCaptureAttempt attempt,
        List<(string Hash, IdentityStatement Statement)> rows,
        CancellationToken cancellationToken
    )
    {
        dbContext.ChangeTracker.Clear();
        // Each statement must see rows another recorder committed while this one waited for them.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var recorded = await dbContext
            .Set<IdentityCapture>()
            .AsNoTracking()
            .FirstOrDefaultAsync(capture => capture.Id == attempt.Id, cancellationToken);
        if (recorded != null)
            return recorded;

        long? setId = rows.Count == 0 ? null : await StoreSet(dbContext, rows, cancellationToken);
        var capture = NewCapture(attempt, rows.Count, setId);
        dbContext.Add(capture);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return capture;
    }

    private static IdentityCapture NewCapture(
        IdentityCaptureAttempt attempt,
        int rowsKept,
        long? setId
    ) =>
        new()
        {
            Id = attempt.Id,
            FeedKey = attempt.FeedKey,
            SubjectKey = attempt.SubjectKey,
            SourceUrl = attempt.SourceUrl.GetComponents(
                UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.UriEscaped
            ),
            RequestedAt = attempt.RequestedAt,
            RequestsSent = attempt.RequestsSent,
            LastRequestSentAt = attempt.LastRequestSentAt,
            CapturedAt = attempt.CapturedAt,
            RecordedAt = DateTime.UtcNow,
            SourceAvailableAt = attempt.SourceAvailableAt,
            AvailabilityBasis =
                attempt.SourceAvailableAt == null
                    ? IdentityAvailabilityBasis.NotDemonstrated
                    : IdentityAvailabilityBasis.StatedBySource,
            HttpLastModified = Header(attempt.HttpLastModified),
            HttpETag = Header(attempt.HttpETag),
            Sha256 = attempt.Sha256,
            ParserVersion = attempt.ParserVersion,
            StatedEffectiveOn = attempt.StatedEffectiveOn,
            Outcome =
                attempt.Outcome == IdentityCaptureOutcome.Accepted && setId == null
                    ? IdentityCaptureOutcome.Empty
                    : attempt.Outcome,
            FailureCode = attempt.Failure?.Code,
            ExceptionType = attempt.Failure?.ExceptionType,
            RowsRead = attempt.RowsRead,
            RowsUnusable = attempt.RowsUnusable,
            RowsKept = rowsKept,
            ObservationSetId = setId,
            CorrectsCaptureId = attempt.CorrectsCaptureId,
        };

    // A header its column cannot hold is left out: a cut one is a value the source never sent.
    private static string Header(string value) => IsStorable(value, 256) ? value : null;

    private static bool IsStorable(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<IdentityStatement> statements
    )
    {
        var entity = dbContext.Model.FindEntityType(typeof(IdentityObservation));
        int Limit(string property) =>
            entity.FindProperty(property).GetMaxLength()
            ?? throw new InvalidOperationException($"{property} has no maximum length.");

        (Func<IdentityStatement, string> Field, int Limit)[] columns =
        [
            (row => row.Cik, Limit(nameof(IdentityObservation.Cik))),
            (row => row.Isin, Limit(nameof(IdentityObservation.Isin))),
            (row => row.Cusip, Limit(nameof(IdentityObservation.Cusip))),
            (row => row.Symbol, Limit(nameof(IdentityObservation.Symbol))),
            (row => row.Venue, Limit(nameof(IdentityObservation.Venue))),
            (row => row.Name, Limit(nameof(IdentityObservation.Name))),
            (row => row.StatedAssetClass, Limit(nameof(IdentityObservation.StatedAssetClass))),
            (row => row.StatedSecurityType, Limit(nameof(IdentityObservation.StatedSecurityType))),
            (
                row => row.StatedSecurityGroup,
                Limit(nameof(IdentityObservation.StatedSecurityGroup))
            ),
        ];
        return statements.All(row =>
            columns.All(column => IsStorable(Stated(column.Field(row)), column.Limit))
        );
    }

    // PostgreSQL counts characters, not UTF-16 units, and its text holds neither a NUL nor half a
    // surrogate pair.
    private static bool IsStorable(string value, int limit)
    {
        var characters = 0;
        for (var index = 0; index < (value?.Length ?? 0); characters++)
        {
            if (!Rune.TryGetRuneAt(value, index, out var rune) || rune.Value == 0)
                return false;
            index += rune.Utf16SequenceLength;
        }
        return characters <= limit;
    }

    private static async Task<long> StoreSet(
        EquiblesFinancialDbContext dbContext,
        List<(string Hash, IdentityStatement Statement)> rows,
        CancellationToken cancellationToken
    )
    {
        var hashes = rows.Select(row => row.Hash).ToList();
        var ids = await StoredIds(dbContext, hashes, cancellationToken);
        if (ids.Count < rows.Count)
        {
            var known = ids.Keys.ToHashSet(StringComparer.Ordinal);
            await Insert(
                dbContext,
                rows.Where(row => !known.Contains(row.Hash)).ToList(),
                cancellationToken
            );
            ids = await StoredIds(dbContext, hashes, cancellationToken);
        }

        var members = ids.Values.Order().ToArray();
        if (members.Length != rows.Count)
            throw new InvalidOperationException(
                $"Stored {members.Length} of {rows.Count} identity observations."
            );
        var setHash = Hash(
            string.Join(',', members.Select(id => id.ToString(CultureInfo.InvariantCulture)))
        );
        await dbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "IdentityObservationSet" ("SetHash", "ObservationIds", "ObservationCount")
            VALUES ({0}, {1}, {2})
            ON CONFLICT ("SetHash") DO NOTHING
            """,
            [setHash, members, members.Length],
            cancellationToken
        );
        return await dbContext
            .Set<IdentityObservationSet>()
            .Where(set => set.SetHash == setHash)
            .Select(set => set.Id)
            .SingleAsync(cancellationToken);
    }

    private static Task<Dictionary<string, long>> StoredIds(
        EquiblesFinancialDbContext dbContext,
        List<string> hashes,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Set<IdentityObservation>()
            .Where(row => hashes.Contains(row.ContentHash))
            .Select(row => new { row.ContentHash, row.Id })
            .ToDictionaryAsync(
                row => row.ContentHash,
                row => row.Id,
                StringComparer.Ordinal,
                cancellationToken
            );

    private static Task<int> Insert(
        EquiblesFinancialDbContext dbContext,
        List<(string Hash, IdentityStatement Statement)> rows,
        CancellationToken cancellationToken
    )
    {
        string[] Column(Func<IdentityStatement, string> field) =>
            rows.Select(row => Stated(field(row.Statement))).ToArray();

        object[] columns =
        [
            rows.Select(row => row.Hash).ToArray(),
            Column(row => row.Cik),
            Column(row => row.Isin),
            Column(row => row.Cusip),
            Column(row => row.Symbol),
            Column(row => row.Venue),
            Column(row => row.Name),
            Column(row => row.StatedAssetClass),
            Column(row => row.StatedSecurityType),
            Column(row => row.StatedSecurityGroup),
            rows.Select(row => (int)row.Statement.Standing).ToArray(),
        ];
        return dbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "IdentityObservation" ("ContentHash", "Cik", "Isin", "Cusip", "Symbol", "Venue",
                "Name", "StatedAssetClass", "StatedSecurityType", "StatedSecurityGroup", "Standing")
            SELECT * FROM unnest({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}, {9}, {10})
            ON CONFLICT ("ContentHash") DO NOTHING
            """,
            columns,
            cancellationToken
        );
    }

    // A blank and a missing value are one observation: neither states anything.
    private static string Stated(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // Each field carries its length, so no two different rows can join into the same text.
    private static string ContentHash(IdentityStatement statement)
    {
        var text = new StringBuilder();
        string[] fields =
        [
            statement.Cik,
            statement.Isin,
            statement.Cusip,
            statement.Symbol,
            statement.Venue,
            statement.Name,
            statement.StatedAssetClass,
            statement.StatedSecurityType,
            statement.StatedSecurityGroup,
        ];
        foreach (var field in fields.Select(Stated))
        {
            text.Append(CultureInfo.InvariantCulture, $"{field?.Length ?? -1}:{field};");
        }
        text.Append(CultureInfo.InvariantCulture, $"{(int)statement.Standing}");
        return Hash(text.ToString());
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
