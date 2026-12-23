using System.Text.Json;
using Equibles.Mcp.Extensions;
using Equibles.Sec.FinancialFacts.Mcp.Extensions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Equibles.IntegrationTests.Mcp;

public class RevenueBreakdownToolMetadataTests
{
    [Fact]
    public void RegisteredTool_MetadataAndSchema_MatchBaseline()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEquiblesMcp(builder => builder.AddFinancialFacts());
        using var provider = services.BuildServiceProvider();
        var tools = provider.GetServices<McpServerTool>();
        var tool = tools.Select(t => t.ProtocolTool).Single(t => t.Name == "GetRevenueBreakdown");
        using var expected = JsonDocument.Parse(RevenueBreakdownToolBaseline.Read("tool.json"));
        var actual = JsonSerializer.SerializeToElement(tool, McpJsonUtilities.DefaultOptions);

        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual), actual.GetRawText());
    }
}
