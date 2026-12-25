using System.Text.Json;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Equibles.Mcp;

/// <summary>
/// Decorates a tool that reads one <c>ticker</c>, so the symbol of a line its exchange replaced with a new ISIN reads the
/// line that trades on, and the answer opens by saying so. A date or period from before the replacement is asked of the
/// old symbol as ever, and the tool's own miss then names the new one. A tool that changes something never reads another
/// symbol than the one it was given, and a list of tickers resolves as each tool resolves it.
/// </summary>
public class ReplacedListingTool(McpServerTool inner, ILogger<ReplacedListingTool> logger)
    : McpServerTool
{
    private const string TickerArgument = "ticker";

    public override Tool ProtocolTool => inner.ProtocolTool;

    public override IReadOnlyList<object> Metadata => inner.Metadata;

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default
    )
    {
        var arguments = request?.Params?.Arguments;
        if (
            ProtocolTool?.Annotations?.ReadOnlyHint != true
            || arguments == null
            || !arguments.TryGetValue(TickerArgument, out var asked)
            || asked.ValueKind != JsonValueKind.String
            || await Find(request.Services, asked.GetString(), cancellationToken)
                is not { } replaced
        )
            return await inner.InvokeAsync(request, cancellationToken);

        if (ReplacedListingPeriod.IsBefore(replaced.ReplacedOn, arguments.Select(Text)))
        {
            var refused = await inner.InvokeAsync(request, cancellationToken);
            if (refused?.Content?.OfType<TextContentBlock>().LastOrDefault() is { } last)
                last.Text += $"\n\n{replaced.Pointer}";
            return refused;
        }

        arguments[TickerArgument] = JsonSerializer.SerializeToElement(replaced.Successor);
        try
        {
            var result = await inner.InvokeAsync(request, cancellationToken);
            if (result?.Content?.OfType<TextContentBlock>().FirstOrDefault() is { } first)
                first.Text = $"{replaced.ReadNotice}\n\n{first.Text}";
            else
                result?.Content?.Insert(0, new TextContentBlock { Text = replaced.ReadNotice });
            return result;
        }
        finally
        {
            // Whatever records the call afterwards sees what the caller sent.
            arguments[TickerArgument] = asked;
        }
    }

    // A failed lookup leaves the call as it was: the symbol then reads "not found", which is never the wrong line.
    private async Task<ReplacedListing> Find(
        IServiceProvider services,
        string symbol,
        CancellationToken cancellationToken
    )
    {
        if (services?.GetService<EquityIssuerRepository>() is not { } issuers)
            return null;
        try
        {
            return await issuers.FindReplacedListing(symbol, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Looking for the line that replaced a symbol failed");
            return null;
        }
    }

    private static KeyValuePair<string, string> Text(KeyValuePair<string, JsonElement> argument) =>
        new(
            argument.Key,
            argument.Value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => argument.Value.GetString(),
                _ => argument.Value.GetRawText(),
            }
        );
}
