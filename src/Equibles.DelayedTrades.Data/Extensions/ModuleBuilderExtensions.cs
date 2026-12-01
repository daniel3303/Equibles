using Equibles.Data;
using Equibles.EquityMarkets.Data.Extensions;
using Equibles.Prices.Data.Extensions;

namespace Equibles.DelayedTrades.Data.Extensions;

public static class ModuleBuilderExtensions
{
    public static EquiblesModuleBuilder AddDelayedTrades(this EquiblesModuleBuilder builder)
    {
        builder.AddEquityMarkets();
        builder.AddPrices();
        return builder.AddModule<DelayedTradesModuleConfiguration>();
    }
}
