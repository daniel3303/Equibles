using Equibles.Mcp;
using Equibles.Prices.Mcp.Tools;

namespace Equibles.Prices.Mcp.Extensions;

public static class McpBuilderExtensions
{
    public static EquiblesMcpBuilder AddStockPrices(this EquiblesMcpBuilder builder)
    {
        return builder.AddModule<AssemblyMcpModule<StockPriceTools>>();
    }
}
