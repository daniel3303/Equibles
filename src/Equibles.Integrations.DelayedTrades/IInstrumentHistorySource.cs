namespace Equibles.Integrations.DelayedTrades;

// A venue's archive of one instrument's every session, asked by the short name its session tables state. It serves a
// line the venue no longer lists, for which no other source of the venue names a ticker.
public interface IInstrumentHistorySource
{
    string SourceKey { get; }

    string TermsUrl { get; }

    string HistoryUrl(string name);

    // Throws when the page cannot be read whole (a failed request, a truncated page, another shape or another name).
    Task<InstrumentHistoryPage> FetchHistory(string name, CancellationToken cancellationToken);
}
