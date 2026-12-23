using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.IdentityEvidence;

/// <summary>
/// One read of a source, ready to record. Its id is made with it, so recording the same attempt
/// again after a lost answer stores nothing twice.
/// </summary>
public sealed record IdentityCaptureAttempt
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string FeedKey { get; init; }
    public required string SubjectKey { get; init; }
    public required Uri SourceUrl { get; init; }
    public required DateTime RequestedAt { get; init; }
    public required int RequestsSent { get; init; }
    public DateTime? LastRequestSentAt { get; init; }
    public required DateTime CapturedAt { get; init; }
    public required int ParserVersion { get; init; }

    /// <summary>An accepted read whose <see cref="Statements"/> are empty is recorded as empty.</summary>
    public required IdentityCaptureOutcome Outcome { get; init; }

    public DateTime? SourceAvailableAt { get; init; }
    public string HttpLastModified { get; init; }
    public string HttpETag { get; init; }
    public string Sha256 { get; init; }
    public DateOnly? StatedEffectiveOn { get; init; }
    public IdentityCaptureFailure Failure { get; init; }
    public int RowsRead { get; init; }
    public int RowsUnusable { get; init; }
    public IReadOnlyCollection<IdentityStatement> Statements { get; init; } = [];
    public Guid? CorrectsCaptureId { get; init; }
}
