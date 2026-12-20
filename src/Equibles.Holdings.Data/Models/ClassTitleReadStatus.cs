namespace Equibles.Holdings.Data.Models;

/// <summary>
/// How the last read of a 13D/13G cover's share class title ended. A filing without a status has
/// not been read for its title.
/// </summary>
public enum ClassTitleReadStatus
{
    /// <summary>The cover was read and its title is stored.</summary>
    Stated = 1,

    /// <summary>The cover was read and the reader found no title on it; final.</summary>
    NotStated = 2,

    /// <summary>EDGAR does not serve the document, or the reader refused it; final.</summary>
    Refused = 3,

    /// <summary>The read failed for a passing reason and is due again at the stored time.</summary>
    RetryPending = 4,

    /// <summary>
    /// Every allowed read failed for a reason that should have passed; final, and counted apart
    /// from <see cref="Refused"/> because nothing was learned about the document.
    /// </summary>
    Abandoned = 5,
}
