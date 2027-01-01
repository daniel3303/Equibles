namespace Equibles.Fred.Repositories.Releases;

/// <summary>Which values a calendar row can state. No vintages are kept, so an older row can state none.</summary>
public enum ReleaseValueStatus
{
    /// <summary>Dated after today: each series states its newest stored value as the previous one.</summary>
    Upcoming,

    /// <summary>
    /// The release's most recent date, with the value it published for at least one of its series. A release that updates
    /// no series here has no value to wait for, so its most recent date reads as released too.
    /// </summary>
    Released,

    /// <summary>
    /// The release's most recent date, and no stored value is known to be its print: the value has not arrived, the release
    /// only revised the period already stored, or the series was first imported since.
    /// </summary>
    Pending,

    /// <summary>A later date of the same release has passed, so the stored values are no longer this row's.</summary>
    Past,
}
