using Equibles.Congress.Data.Models;
using Equibles.Congress.HostedService.Models;
using Equibles.Congress.HostedService.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Congress;

public class CongressionalTradeReplayGateTests
{
    private const CongressionalFilingKind House =
        CongressionalFilingKind.HousePeriodicTransactionReport;
    private const CongressionalFilingKind Senate =
        CongressionalFilingKind.SenatePeriodicTransactionReport;

    [Theory]
    [InlineData(House, true, false, 4)]
    [InlineData(House, true, true, 4)]
    [InlineData(House, false, true, 4)]
    [InlineData(House, false, false, 11)]
    [InlineData(Senate, true, false, 4)]
    [InlineData(Senate, false, true, 4)]
    [InlineData(Senate, false, false, 7)]
    public void SelectTradeParserVersion_EvidenceAndTickerScope_ActivatesExpectedVersion(
        CongressionalFilingKind kind,
        bool evidenceBackfillPending,
        bool tickerScopeRestricted,
        int expectedVersion
    )
    {
        CongressionalTradeSyncService
            .SelectTradeParserVersion(kind, evidenceBackfillPending, tickerScopeRestricted)
            .Should()
            .Be(expectedVersion);
    }

    [Fact]
    public void LogFilingVerdicts_SeparatesParsedZeroFromPaperAndUnknown()
    {
        var logger = Substitute.For<ILogger>();
        var date = new DateOnly(2024, 3, 5);
        CongressionalTradeSyncService.LogFilingVerdicts(
            logger,
            House,
            [
                new("parsed-zero", date, 0, Verdict: CongressionalFilingVerdict.Parsed),
                new("parsed-with-trade", date, 1, Verdict: CongressionalFilingVerdict.Parsed),
                new("parsed-with-rejection", date, 0, 1, CongressionalFilingVerdict.Parsed),
                new("paper", date, 0, Verdict: CongressionalFilingVerdict.UnreadablePaper),
                new("paper", date, 0, Verdict: CongressionalFilingVerdict.UnreadablePaper),
                new("legacy-one", date, 0),
                new("legacy-two", date, 0),
            ],
            11
        );

        var state = logger
            .ReceivedCalls()
            .Select(call => call.GetArguments()[2])
            .Cast<IReadOnlyList<KeyValuePair<string, object>>>()
            .Select(properties => properties.ToDictionary())
            .ToList();
        var summary = state.Should().ContainSingle(log => log.ContainsKey("FilingCount")).Which;
        summary["FilingCount"].Should().Be(6);
        summary["ParsedZeroItemFilingCount"].Should().Be(1);
        summary["UnreadablePaperFilingCount"].Should().Be(1);
        summary["UnknownVerdictFilingCount"].Should().Be(2);
        var paper = state.Should().ContainSingle(log => log.ContainsKey("FilingVerdict")).Which;
        paper["SourceId"].Should().Be("paper");
        paper["FilingDate"].Should().Be(date);
        paper["FilingKind"].Should().Be(House);
        paper["FilingVerdict"].Should().Be(CongressionalFilingVerdict.UnreadablePaper);
        paper["ParserVersion"].Should().Be(11);
    }

    [Fact]
    public void DescribePartialFiling_NamesTheFilingAndBothCounts()
    {
        var message = CongressionalTradeSyncService.DescribePartialFiling(
            House,
            new ProcessedFiling("20024680", new DateOnly(2024, 3, 5), 3, RejectedRowCount: 2),
            7
        );

        message.Should().Contain("20024680");
        message.Should().Contain("2024-03-05");
        message.Should().Contain("2 transaction rows could not be parsed");
        message.Should().Contain("(3 parsed)");
        message.Should().Contain("parser version 7");
    }

    [Fact]
    public void DescribeTickerConflict_NamesTheSourceRowAndBothTickers()
    {
        var message = CongressionalTradeSyncService.DescribeTickerConflict(
            new CongressionalTradeSyncService.TradeTickerConflict(
                House,
                "20024680",
                4,
                "IRA",
                "SCHW"
            ),
            7
        );

        message.Should().Contain("20024680 row 4");
        message.Should().Contain("reads ticker SCHW");
        message.Should().Contain("filed IRA");
    }
}
