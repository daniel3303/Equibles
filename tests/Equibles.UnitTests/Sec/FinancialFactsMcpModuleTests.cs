using Equibles.Core.Contracts;
using Equibles.Mcp;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Mcp.Extensions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class FinancialFactsMcpModuleTests
{
    // The dividend tool reads the filed-dividend evidence when it is registered and otherwise marks
    // every empty answer, so a host that adds the financial-facts module must get it beside the tools.
    [Fact]
    public void AddFinancialFacts_RegistersTheFiledDividendEvidenceBesideTheTools()
    {
        var services = new ServiceCollection();
        var mcpServerBuilder = Substitute.For<IMcpServerBuilder>();
        var builder = new EquiblesMcpBuilder(services, mcpServerBuilder);

        builder.AddFinancialFacts();
        foreach (var module in builder.Modules)
            module.RegisterTools(mcpServerBuilder, services);

        services
            .Should()
            .ContainSingle(descriptor => descriptor.ServiceType == typeof(IFiledDividendEvidence))
            .Which.ImplementationType.Should()
            .Be(typeof(FiledDividendEvidence));
    }
}
