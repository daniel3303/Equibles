namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// How one read of an identity source ended. Only <see cref="Accepted"/> is evidence: every other
/// outcome records that the attempt was made and proves nothing about any security.
/// </summary>
public enum IdentityCaptureOutcome
{
    Accepted = 1,

    /// <summary>The answer was read whole and stated no identity row of the feed's scope.</summary>
    Empty = 2,

    DownloadFailed = 3,

    /// <summary>The source answered that it has published nothing for the subject yet.</summary>
    Unpublished = 4,

    /// <summary>The source answered in a form the reader does not support yet.</summary>
    Unsupported = 5,

    /// <summary>An answer arrived and the reader refused it: a changed layout, another subject's file, or a row no column can hold.</summary>
    Refused = 6,

    /// <summary>
    /// The reader gave up, such as on a host shutdown during a backoff. It says nothing about the
    /// source, so it counts neither as coverage nor as a failure of the source.
    /// </summary>
    Abandoned = 7,
}
