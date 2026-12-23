namespace Equibles.Core.Contracts;

/// <summary>
/// Bounded classification of an answer that found nothing, so a host can tell a request it does
/// not serve from data it should hold. Code marks the outcome where the answer is decided, into
/// the scope its caller opened; an unmarked answer says nothing either way.
/// </summary>
public static class AnswerOutcome
{
    // The identifier names nothing the host lists (a ticker, an ISIN).
    public const string UnknownIdentifier = "unknown_identifier";

    // The subject is listed and the host holds nothing for the request.
    public const string NoData = "no_data";

    // The request is one the tool does not serve by design (a venue outside a reader's coverage).
    public const string OutsideCoverage = "outside_coverage";

    // The identifier is malformed.
    public const string InvalidInput = "invalid_input";

    public const int MaximumSubjectLength = 200;

    private static readonly AsyncLocal<Scope> Current = new();

    // The outcome a call reports when it marked several: data the host should hold comes first,
    // because it is the one a host can repair.
    private static readonly string[] Precedence =
    [
        NoData,
        UnknownIdentifier,
        OutsideCoverage,
        InvalidInput,
    ];

    /// <summary>
    /// Records that the running call found nothing for <paramref name="subject"/>. Mark it
    /// where the answer is final, never where a fallback lookup may still succeed. A call that
    /// marks several outcomes reports the first of <see cref="Precedence"/> with its own subjects,
    /// so a batch names each identifier it missed. Outside an open scope it does nothing.
    /// </summary>
    public static void Mark(string outcome, string subject = null)
    {
        var scope = Current.Value;
        if (scope == null || Array.IndexOf(Precedence, outcome) < 0)
        {
            return;
        }
        scope.Add(outcome, subject?.Trim());
    }

    /// <summary>
    /// Records the free-text request (a search query) behind an answer that found nothing, so a
    /// host can see what was searched; it is kept apart from the identifiers and only the first one
    /// a call states is kept. Outside an open scope it does nothing.
    /// </summary>
    public static void MarkQuery(string query)
    {
        Current.Value?.SetQuery(query?.Trim());
    }

    // Opened around one call (the MCP tool decorator does); the marks of everything the call awaits land in it.
    public static Scope Begin()
    {
        var scope = new Scope();
        Current.Value = scope;
        return scope;
    }

    public sealed class Scope
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, List<string>> _marks = new(StringComparer.Ordinal);

        public void Add(string outcome, string subject)
        {
            lock (_gate)
            {
                if (!_marks.TryGetValue(outcome, out var subjects))
                {
                    _marks[outcome] = subjects = [];
                }
                if (!string.IsNullOrEmpty(subject) && !subjects.Contains(subject))
                {
                    subjects.Add(subject);
                }
            }
        }

        private string _query;

        public void SetQuery(string query)
        {
            lock (_gate)
            {
                if (_query == null && !string.IsNullOrEmpty(query))
                {
                    _query =
                        query.Length <= MaximumSubjectLength
                            ? query
                            : query[..MaximumSubjectLength];
                }
            }
        }

        // The free-text request of an answer that found nothing, or null when none was stated or
        // nothing was marked.
        public string Query
        {
            get
            {
                lock (_gate)
                {
                    return _marks.Count == 0 ? null : _query;
                }
            }
        }

        // The reported outcome and the identifiers marked under it, or nulls for an unmarked call.
        public (string Outcome, string Subject) Read()
        {
            lock (_gate)
            {
                var outcome = Precedence.FirstOrDefault(_marks.ContainsKey);
                if (outcome == null || _marks[outcome].Count == 0)
                {
                    return (outcome, null);
                }
                var joined = string.Join(", ", _marks[outcome]);
                return (
                    outcome,
                    joined.Length <= MaximumSubjectLength ? joined : joined[..MaximumSubjectLength]
                );
            }
        }
    }
}
