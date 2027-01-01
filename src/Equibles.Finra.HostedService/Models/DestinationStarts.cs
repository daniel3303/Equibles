namespace Equibles.Finra.HostedService.Models;

/// <summary>
/// The starts of the listing rows would move to. A row it refuses would be withdrawn there by the next
/// pass, so it does not move; one an undecided start refuses waits, since withdrawing it is final.
/// </summary>
/// <param name="IsUndecided">
/// The listing is a fund's own and its start is not settled, so no row is taken yet.
/// </param>
/// <param name="AdmitsFrom">The first date its settled starts admit, or null for every date.</param>
/// <param name="UndecidedBefore">
/// The date before which a cover-page start that is new, changing or going refuses, or null.
/// </param>
public sealed record DestinationStarts(
    bool IsUndecided = false,
    DateOnly? AdmitsFrom = null,
    DateOnly? UndecidedBefore = null
)
{
    public bool Refuses(DateOnly lastDay) => lastDay < AdmitsFrom;

    public bool Waits(DateOnly lastDay) =>
        IsUndecided || (!Refuses(lastDay) && lastDay < UndecidedBefore);
}
