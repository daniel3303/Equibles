using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec.Contracts;

/// <summary>Keeps nothing; used where no storing sink is registered (the MCP server, the web app, tests).</summary>
public sealed class NullSecTickerDirectoryCaptureSink : ISecTickerDirectoryCaptureSink
{
    public static readonly NullSecTickerDirectoryCaptureSink Instance = new();

    public Task Captured(SecTickerDirectoryCapture capture) => Task.CompletedTask;
}
