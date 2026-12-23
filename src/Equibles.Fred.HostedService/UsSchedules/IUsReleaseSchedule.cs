namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// The release schedule a US agency publishes itself. Releases map to FRED's numeric release ids
/// through an explicit table of the publisher's own ids or exact titles, never by similarity.
/// </summary>
public interface IUsReleaseSchedule
{
    string Publisher { get; }

    string Address { get; }

    /// <summary>The FRED releases this agency publishes; a failed read leaves them alone.</summary>
    IReadOnlyCollection<int> ReleaseIds { get; }

    /// <summary>
    /// Throws <see cref="InvalidDataException"/> when the body is not the schedule it was asked
    /// for, since the dates it lists replace the stored ones.
    /// </summary>
    UsScheduleReading Parse(string body);
}
