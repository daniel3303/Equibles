using System.Collections.Concurrent;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// The over-the-counter lines FINRA stated no record for, per settlement date, kept for the life of
/// the process. FINRA does not list every line and no longer revises these dates, so asking again
/// each cycle would never end. A date is forgotten when the lines admitted for it change.
/// </summary>
[Service(ServiceLifetime.Singleton)]
public sealed class OverTheCounterUnlistedLines
{
    private readonly ConcurrentDictionary<DateOnly, Answer> _answers = new();

    /// <summary>The lines not to ask for again on the date, among exactly these admitted ones.</summary>
    public IReadOnlySet<EquityListingReference> On(
        DateOnly date,
        IReadOnlyCollection<EquityListingReference> admitted
    ) =>
        _answers.TryGetValue(date, out var answer) && answer.Admitted.SetEquals(admitted)
            ? answer.Unlisted
            : new HashSet<EquityListingReference>();

    public void Add(
        DateOnly date,
        IReadOnlyCollection<EquityListingReference> admitted,
        IEnumerable<EquityListingReference> unlisted
    ) =>
        _answers[date] = new Answer(
            admitted.ToHashSet(),
            On(date, admitted).Concat(unlisted).ToHashSet()
        );

    private sealed record Answer(
        HashSet<EquityListingReference> Admitted,
        HashSet<EquityListingReference> Unlisted
    );
}
