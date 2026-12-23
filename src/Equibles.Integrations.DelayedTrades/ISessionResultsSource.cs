namespace Equibles.Integrations.DelayedTrades;

// A venue's own table of one session's results: a ready-made bar per line, published after the close and kept for
// years. It repairs the daily price feed's bars; it is never read as prints.
public interface ISessionResultsSource
{
    string SourceKey { get; }

    string TermsUrl { get; }

    string SourceUrl(DateOnly sessionDate);

    // Throws when the page cannot be read whole (a failed request, a truncated page, another shape or another date).
    Task<SessionResultsPage> Fetch(DateOnly sessionDate, CancellationToken cancellationToken);
}
