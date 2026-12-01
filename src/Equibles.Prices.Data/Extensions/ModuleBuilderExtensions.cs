using Equibles.CommonStocks.Data.Extensions;
using Equibles.Data;

namespace Equibles.Prices.Data.Extensions;

public static class ModuleBuilderExtensions
{
    public static EquiblesModuleBuilder AddPrices(this EquiblesModuleBuilder builder)
    {
        builder.AddCommonStocks();
        return builder.AddModule<PricesModuleConfiguration>();
    }
}
