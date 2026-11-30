namespace Equibles.Mcp;

/// <summary>
/// Where the tool decorator hands the host an answer's <see cref="Equibles.Core.Contracts.AnswerOutcome"/>:
/// the <c>HttpContext.Items</c> keys, set only for a call that marked one and did not fail.
/// </summary>
public static class McpAnswerOutcome
{
    // HttpContext.Items key holding one of the AnswerOutcome values.
    public const string OutcomeItem = "Equibles.Mcp.AnswerOutcome";

    // HttpContext.Items key holding what was not found: the identifiers the tool named, comma-separated.
    public const string SubjectItem = "Equibles.Mcp.AnswerSubject";

    // HttpContext.Items key holding the free-text request (a search query) of an answer that found nothing.
    public const string QueryItem = "Equibles.Mcp.AnswerQuery";
}
