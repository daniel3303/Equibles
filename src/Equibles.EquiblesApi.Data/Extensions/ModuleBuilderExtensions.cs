using Equibles.CommonStocks.Data.Extensions;
using Equibles.Data;

namespace Equibles.EquiblesApi.Data.Extensions;

public static class ModuleBuilderExtensions
{
    public static EquiblesModuleBuilder AddEquiblesApi(this EquiblesModuleBuilder builder)
    {
        builder.AddCommonStocks();
        return builder.AddModule<EquiblesApiModuleConfiguration>();
    }
}
