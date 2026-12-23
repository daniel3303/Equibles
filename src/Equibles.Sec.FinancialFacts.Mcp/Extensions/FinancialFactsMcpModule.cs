using Equibles.Core.Contracts;
using Equibles.Mcp;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.Sec.FinancialFacts.Mcp.Extensions;

/// <summary>
/// The financial-statement tools, scanned from this assembly, with the filed-dividend evidence
/// other modules' tools read registered beside them, so every host that adds the module has it.
/// </summary>
public class FinancialFactsMcpModule : IEquiblesMcpModule
{
    public void RegisterTools(IMcpServerBuilder builder, IServiceCollection services)
    {
        services.TryAddScoped<IFiledDividendEvidence, FiledDividendEvidence>();
        builder.WithToolsFromAssembly(typeof(FinancialStatementTools).Assembly);
    }
}
