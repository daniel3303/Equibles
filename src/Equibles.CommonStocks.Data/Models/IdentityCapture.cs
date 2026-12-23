using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// One attempt to read an identity source, unchanged and failed attempts included, so a day the
/// source was read and said the same differs from a day nobody read it. It outlives the raw file,
/// and a correction is a new capture naming the one it corrects. Append-only, enforced by a trigger.
/// </summary>
[Index(nameof(FeedKey), nameof(SubjectKey), nameof(CapturedAt))]
[Index(nameof(FeedKey), nameof(StatedEffectiveOn))]
public class IdentityCapture
{
    public Guid Id { get; set; }

    [Required, MaxLength(64)]
    public string FeedKey { get; set; }

    /// <summary>The source's own key for what was read: its product id or file name, never a stored row's id.</summary>
    [Required, MaxLength(200)]
    public string SubjectKey { get; set; }

    /// <summary>Scheme, host and path only; a query string can carry a credential.</summary>
    [Required, MaxLength(1000)]
    public string SourceUrl { get; set; }

    /// <summary>When the read was asked for, before any rate limit wait, backoff or retry.</summary>
    public DateTime RequestedAt { get; set; }

    /// <summary>Requests sent for this read, retried ones included; zero when it ended before the first.</summary>
    public int RequestsSent { get; set; }

    /// <summary>When the last of those requests was sent: the one answered, if any was.</summary>
    public DateTime? LastRequestSentAt { get; set; }

    /// <summary>The instant the whole answer was in hand, or the attempt failed.</summary>
    public DateTime CapturedAt { get; set; }

    /// <summary>When this row was written.</summary>
    public DateTime RecordedAt { get; set; }

    /// <summary>Set only when the source itself shows when the data became available.</summary>
    public DateTime? SourceAvailableAt { get; set; }

    public IdentityAvailabilityBasis AvailabilityBasis { get; set; }

    /// <summary>The response header as sent, kept as a validator and never read as availability.</summary>
    [MaxLength(256)]
    public string HttpLastModified { get; set; }

    [MaxLength(256)]
    public string HttpETag { get; set; }

    [MaxLength(64)]
    public string Sha256 { get; set; }

    public int ParserVersion { get; set; }

    /// <summary>The date the source states its rows are for; null when it states none.</summary>
    public DateOnly? StatedEffectiveOn { get; set; }

    public IdentityCaptureOutcome Outcome { get; set; }

    [MaxLength(32)]
    public string FailureCode { get; set; }

    /// <summary>The exception's type name; its message may quote an address or a header, so it is never stored.</summary>
    [MaxLength(200)]
    public string ExceptionType { get; set; }

    /// <summary>Every row the answer held.</summary>
    public int RowsRead { get; set; }

    /// <summary>Rows read that lacked a field the feed needs, so an accepted capture shows how partial it is.</summary>
    public int RowsUnusable { get; set; }

    /// <summary>Distinct rows stored, so fewer than the usable ones when the answer repeats a row.</summary>
    public int RowsKept { get; set; }

    /// <summary>Present exactly when the capture was accepted.</summary>
    public long? ObservationSetId { get; set; }
    public virtual IdentityObservationSet ObservationSet { get; set; }

    public Guid? CorrectsCaptureId { get; set; }
    public virtual IdentityCapture CorrectsCapture { get; set; }
}
