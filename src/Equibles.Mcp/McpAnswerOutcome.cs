namespace Equibles.Mcp;

/// <summary>
/// Bounded classification of a tool answer that found nothing, handed to the host through
/// <c>HttpContext.Items</c> so it can tell a request it does not serve from data it should hold.
/// A tool marks the outcome where it decides it; an unmarked answer says nothing either way.
/// </summary>
public static class McpAnswerOutcome
{
    // The identifier names nothing the host lists (a ticker, an ISIN).
    public const string UnknownIdentifier = "unknown_identifier";

    // The subject is listed and the host holds nothing for the request.
    public const string NoData = "no_data";

    // The request is one the tool does not serve by design (a venue outside a reader's coverage).
    public const string OutsideCoverage = "outside_coverage";

    // The identifier is malformed.
    public const string InvalidInput = "invalid_input";

    // HttpContext.Items key holding one of the outcome values above.
    public const string OutcomeItem = "Equibles.Mcp.AnswerOutcome";

    // HttpContext.Items key holding what was not found: the identifiers the tool named, comma-separated.
    public const string SubjectItem = "Equibles.Mcp.AnswerSubject";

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
    /// Records that the running tool call found nothing for <paramref name="subject"/>. Mark it
    /// where the answer is final, never where a fallback lookup may still succeed. A call that
    /// marks several outcomes reports the first of <see cref="Precedence"/> with its own subjects,
    /// so a batch names each identifier it missed. Outside a tool call it does nothing.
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

    // Opened by the tool decorator around one invocation; the marks of everything the call awaits land in it.
    internal static Scope Begin()
    {
        var scope = new Scope();
        Current.Value = scope;
        return scope;
    }

    internal sealed class Scope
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
