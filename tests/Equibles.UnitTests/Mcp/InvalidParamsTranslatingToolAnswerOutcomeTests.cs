using System.Text.Json;
using Equibles.Core.Contracts;
using Equibles.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NSubstitute;

namespace Equibles.UnitTests.Mcp;

/// <summary>
/// A tool that found nothing marks why, and the decorator hands the host that outcome and the
/// identifiers it names through HttpContext.Items.
/// </summary>
public class InvalidParamsTranslatingToolAnswerOutcomeTests
{
    private static readonly JsonElement Schema = JsonDocument
        .Parse("""{"type":"object","properties":{"ticker":{"type":"string"}}}""")
        .RootElement;

    private sealed class StubTool(Func<Task<CallToolResult>> invoke) : McpServerTool
    {
        public override Tool ProtocolTool =>
            new() { Name = "GetStockPrices", InputSchema = Schema };

        public override IReadOnlyList<object> Metadata => [];

        public override async ValueTask<CallToolResult> InvokeAsync(
            RequestContext<CallToolRequestParams> request,
            CancellationToken cancellationToken = default
        ) => await invoke();
    }

    private readonly DefaultHttpContext _httpContext = new();

    private InvalidParamsTranslatingTool Wrap(Func<Task<CallToolResult>> invoke) =>
        new(
            new StubTool(invoke),
            Substitute.For<ILogger<InvalidParamsTranslatingTool>>(),
            new HttpContextAccessor { HttpContext = _httpContext }
        );

    private static CallToolResult Text(string text) =>
        new() { Content = [new TextContentBlock { Text = text }] };

    [Fact]
    public async Task InvokeAsync_ToolReportsAnUnlistedTickerAfterAwaiting_RecordsTheOutcomeAndTicker()
    {
        await Wrap(async () =>
            {
                await Task.Yield();
                return Text(McpToolExecutor.StockNotFound("ZZZQ"));
            })
            .InvokeAsync(null!);

        _httpContext
            .Items[McpAnswerOutcome.OutcomeItem]
            .Should()
            .Be(AnswerOutcome.UnknownIdentifier);
        _httpContext.Items[McpAnswerOutcome.SubjectItem].Should().Be("ZZZQ");
    }

    [Fact]
    public async Task InvokeAsync_VenueSymbolOnAUsOnlyReader_RecordsOutsideCoverage()
    {
        await Wrap(() => Task.FromResult(Text(McpToolExecutor.StockNotFound("XETR:SIE"))))
            .InvokeAsync(null!);

        _httpContext.Items[McpAnswerOutcome.OutcomeItem].Should().Be(AnswerOutcome.OutsideCoverage);
        _httpContext.Items[McpAnswerOutcome.SubjectItem].Should().Be("XETR:SIE");
    }

    [Fact]
    public async Task InvokeAsync_BatchMissingSeveralTickers_NamesEachOnce()
    {
        await Wrap(() =>
            {
                AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, "AAA");
                AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, "BBB");
                AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, "AAA");
                return Task.FromResult(Text("table"));
            })
            .InvokeAsync(null!);

        _httpContext
            .Items[McpAnswerOutcome.OutcomeItem]
            .Should()
            .Be(AnswerOutcome.UnknownIdentifier);
        _httpContext.Items[McpAnswerOutcome.SubjectItem].Should().Be("AAA, BBB");
    }

    // An unknown ticker is the caller's to fix and a listed security with no data is the host's,
    // so the second outranks the first whichever was marked first.
    [Fact]
    public async Task InvokeAsync_BatchWithAnUnknownTickerAndAListedOneWithNoData_ReportsTheMissingData()
    {
        await Wrap(() =>
            {
                AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, "AAA");
                AnswerOutcome.Mark(AnswerOutcome.NoData, "XLON:BP");
                return Task.FromResult(Text("table"));
            })
            .InvokeAsync(null!);

        _httpContext.Items[McpAnswerOutcome.OutcomeItem].Should().Be(AnswerOutcome.NoData);
        _httpContext.Items[McpAnswerOutcome.SubjectItem].Should().Be("XLON:BP");
    }

    // A search that found nothing hands over what was searched; a query stated by a call that
    // found something is not the host's to keep.
    [Fact]
    public async Task InvokeAsync_EmptySearch_RecordsItsQueryAndAFoundSearchRecordsNone()
    {
        await Wrap(() =>
            {
                AnswerOutcome.Mark(AnswerOutcome.NoData, "AAPL");
                AnswerOutcome.MarkQuery("  supply agreement  ");
                return Task.FromResult(Text("No relevant financial documents found."));
            })
            .InvokeAsync(null!);
        var found = new DefaultHttpContext();
        await new InvalidParamsTranslatingTool(
            new StubTool(() =>
            {
                AnswerOutcome.MarkQuery("supply agreement");
                return Task.FromResult(Text("excerpts"));
            }),
            Substitute.For<ILogger<InvalidParamsTranslatingTool>>(),
            new HttpContextAccessor { HttpContext = found }
        ).InvokeAsync(null!);

        _httpContext.Items[McpAnswerOutcome.QueryItem].Should().Be("supply agreement");
        found.Items.ContainsKey(McpAnswerOutcome.QueryItem).Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_LookupTextBuiltBeforeAFallbackSucceeds_RecordsNoOutcome()
    {
        await Wrap(() =>
            {
                _ = McpToolExecutor.StockNotFoundText("SIE.DE");
                return Task.FromResult(Text("rows"));
            })
            .InvokeAsync(null!);

        _httpContext.Items.ContainsKey(McpAnswerOutcome.OutcomeItem).Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_UnmarkedAnswerOrAnErrorResult_RecordsNoOutcome()
    {
        await Wrap(() => Task.FromResult(Text("rows"))).InvokeAsync(null!);
        await Wrap(() =>
            {
                AnswerOutcome.Mark(AnswerOutcome.NoData, "AAPL");
                return Task.FromResult(new CallToolResult { IsError = true });
            })
            .InvokeAsync(null!);

        _httpContext.Items.ContainsKey(McpAnswerOutcome.OutcomeItem).Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_MarkFromAnEarlierCall_DoesNotReachTheNext()
    {
        await Wrap(() => Task.FromResult(Text(McpToolExecutor.StockNotFound("ZZZQ"))))
            .InvokeAsync(null!);
        var next = new DefaultHttpContext();
        var tool = new InvalidParamsTranslatingTool(
            new StubTool(() => Task.FromResult(Text("rows"))),
            Substitute.For<ILogger<InvalidParamsTranslatingTool>>(),
            new HttpContextAccessor { HttpContext = next }
        );

        await tool.InvokeAsync(null!);

        next.Items.ContainsKey(McpAnswerOutcome.OutcomeItem).Should().BeFalse();
    }

    [Fact]
    public void MarkTickerResolutionError_ClassifiesUsOnlyNotFoundAndAmbiguous()
    {
        var usOnly = AnswerOutcome.Begin();
        var usOnlyMsg = Equibles.CommonStocks.Data.Helpers.EquityListingSymbol.UsOnlyNotice(
            "XETR:SIE"
        );
        McpToolExecutor.MarkTickerResolutionError("XETR:SIE", usOnlyMsg).Should().Be(usOnlyMsg);
        usOnly.Read().Should().Be((AnswerOutcome.OutsideCoverage, "XETR:SIE"));

        var notFound = AnswerOutcome.Begin();
        McpToolExecutor.MarkTickerResolutionError("ZZZQ", "Stock 'ZZZQ' not found.");
        notFound.Read().Should().Be((AnswerOutcome.UnknownIdentifier, "ZZZQ"));

        var ambiguous = AnswerOutcome.Begin();
        McpToolExecutor.MarkTickerResolutionError("DUP", "Listed security 'DUP' is ambiguous.");
        ambiguous.Read().Should().Be(((string)null, (string)null));
    }

    [Theory]
    [InlineData("Listed security 'DUP' is ambiguous. Name the listing by its ID: A; B.")]
    [InlineData("Listing 'DUP' is ambiguous. Pass the MIC:TICKER spelling of the one you mean: A.")]
    public void MarkTickerResolutionError_AmbiguityNamingItsCandidates_StaysUnmarked(string error)
    {
        var outcome = AnswerOutcome.Begin();

        McpToolExecutor.MarkTickerResolutionError("DUP", error).Should().Be(error);

        outcome.Read().Should().Be(((string)null, (string)null));
    }
}
