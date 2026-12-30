using Microsoft.Extensions.Logging;

namespace Equibles.Mcp;

public class McpToolRunner
{
    private readonly ILogger _logger;
    private readonly Func<string, Exception, string, Task> _reportError;

    public McpToolRunner(ILogger logger, Func<string, Exception, string, Task> reportError)
    {
        _logger = logger;
        _reportError = reportError;
    }

    /// <summary>
    /// Runs one tool call. <paramref name="lead"/>, when given, is read after the answer and opens it; a null opening
    /// leaves the answer as it is.
    /// </summary>
    public Task<string> Execute(
        Func<Task<string>> action,
        string toolName,
        string context,
        string errorMessage = null,
        Func<Task<string>> lead = null
    ) =>
        McpToolExecutor.Execute(
            lead == null ? action : () => Led(action, lead),
            _logger,
            toolName,
            context,
            _reportError,
            errorMessage
        );

    private static async Task<string> Led(Func<Task<string>> action, Func<Task<string>> lead)
    {
        var answer = await action();
        return await lead() is { } opening
            ? $"{opening}{Environment.NewLine}{Environment.NewLine}{answer}"
            : answer;
    }
}
