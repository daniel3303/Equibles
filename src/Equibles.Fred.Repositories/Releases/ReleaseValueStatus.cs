namespace Equibles.Fred.Repositories.Releases;

/// <summary>Which values a calendar row can state. No vintages are kept, so an older row can state none.</summary>
public enum ReleaseValueStatus
{
    /// <summary>Dated after today: each series states its newest stored value as the previous one.</summary>
    Upcoming,

    /// <summary>The release's most recent date, and at least one of its series has the value it published.</summary>
    Released,

    /// <summary>
    /// The release's most recent date, and no series has a new period since: the value has not arrived, or the release
    /// only revised the period already stored.
    /// </summary>
    Pending,

    /// <summary>A later date of the same release has passed, so the stored values are no longer this row's.</summary>
    Past,
}
