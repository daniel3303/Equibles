using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.Contracts;
using Microsoft.Extensions.Logging;

namespace Equibles.Mcp;

public static class McpToolExecutor
{
    public static DateOnly ParseDateOr(string text, DateOnly fallback) =>
        !string.IsNullOrEmpty(text)
        && DateOnly.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed
        )
            ? parsed
            : fallback;

    public static DateOnly UtcMonthsAgo(int months) =>
        DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(-months));

    public static DateOnly UtcYearsAgo(int years) =>
        DateOnly.FromDateTime(DateTime.UtcNow.AddYears(-years));

    public static (DateOnly Start, DateOnly End) ParseDateRange(
        string startText,
        string endText,
        DateOnly defaultStart
    ) =>
        (
            ParseDateOr(startText, defaultStart),
            ParseDateOr(endText, DateOnly.FromDateTime(DateTime.UtcNow))
        );

    // A venue symbol that reached a US-only reader is not missing; the reader covers US listings only.
    // This is the tool's final answer and marks the call's outcome; StockNotFoundText builds the
    // same reply for a lookup that still has a fallback to try.
    public static string StockNotFound(string ticker)
    {
        AnswerOutcome.Mark(
            EquityListingSymbol.TryParse(ticker, out _, out _)
                ? AnswerOutcome.OutsideCoverage
                : AnswerOutcome.UnknownIdentifier,
            ticker
        );
        return StockNotFoundText(ticker);
    }

    public static string StockNotFoundText(string ticker) =>
        EquityListingSymbol.TryParse(ticker, out _, out _)
            ? EquityListingSymbol.UsOnlyNotice(ticker)
            : $"Stock '{ticker}' not found.";

    // Marks the final empty outcome of a ticker lookup that returned an error message: a venue symbol
    // sent to a US-only reader is outside coverage, an ambiguous match is left unmarked, and any other
    // miss is an unknown identifier.
    public static string MarkTickerResolutionError(string ticker, string error)
    {
        if (error == null)
            return null;
        if (error == EquityListingSymbol.UsOnlyNotice(ticker))
        {
            AnswerOutcome.Mark(AnswerOutcome.OutsideCoverage, ticker);
            return error;
        }
        if (!CommonStockRepositoryExtensions.IsAmbiguousError(error))
        {
            AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, ticker);
        }
        return error;
    }

    public static string NormalizeTicker(string ticker) =>
        TickerNormalizer.NormalizeDashListed(ticker);

    public static async Task<string> Execute(
        Func<Task<string>> action,
        ILogger logger,
        string toolName,
        string context,
        Func<string, Exception, string, Task> reportError,
        string errorMessage = null
    )
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException)
        {
            // A cancellation (host shutdown winding down an in-flight call, an aborted
            // client) is not a fault worth an Errors row — same drop-by-type policy as
            // ErrorReporter. Propagate it so the SDK handles the abort as an abort, but
            // leave a trace: a cancellation storm (client aborting every call, a wedged
            // upstream timing out as TaskCanceledException) must stay visible in logs.
            logger.LogInformation("{ToolName} cancelled — {Context}", toolName, context);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ToolName} failed — {Context}", toolName, context);
            // The reporter receives the exception itself so the recorded row carries the
            // flattened inner chain, not a wrapper's message.
            try
            {
                await reportError(toolName, ex, context);
            }
            catch { }
            // Surface the fault as a fault: returning the message as ordinary tool text made
            // the call count as a success (ErrorCount never moved) and left the calling model
            // unable to tell a failure from an answer. InvalidParamsTranslatingTool turns
            // this into an in-band isError tool result carrying the same message.
            // A tool that raised the fault itself already chose the wording the caller should
            // read, and that wording is the actionable half: "retry the same call" and "an error
            // occurred" ask for very different next steps. Re-wrapping would replace it with the
            // catch-all and leave the calling model unable to tell a retryable stall from a bug.
            if (ex is McpToolFaultException fault)
            {
                throw new McpToolFaultException(fault.Message, null, fault.Reason);
            }
            throw new McpToolFaultException(
                errorMessage ?? $"An error occurred while executing {toolName}. Please try again.",
                null,
                McpToolErrorReason.IsTimeout(ex)
                    ? McpToolErrorReason.Timeout
                    : McpToolErrorReason.ToolFault
            );
        }
    }
}
