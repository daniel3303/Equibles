using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Mcp.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddEquiblesMcp(
        this IServiceCollection services,
        Action<EquiblesMcpBuilder> configureMcp,
        bool stdio = false
    )
    {
        // A client that launches the server as a subprocess speaks over stdin/stdout;
        // every other host serves streamable HTTP.
        var mcpServerBuilder = stdio
            ? services.AddMcpServer().WithStdioServerTransport()
            : services.AddMcpServer().WithHttpTransport();
        // Tools that cache an expensive whole-universe computation (e.g. the
        // short-squeeze board) resolve IMemoryCache, so the builder guarantees it
        // regardless of what the host registers. AddMemoryCache is TryAdd-based —
        // a host that already registered its own cache keeps it.
        services.AddMemoryCache();
        var mcpBuilder = new EquiblesMcpBuilder(services, mcpServerBuilder);
        configureMcp(mcpBuilder);
        WrapToolsWithInvalidParamsTranslation(services);
        return services;
    }

    // The SDK's argument binder throws before any tool body runs, so per-tool
    // try/catch can't reach it — every registered tool is decorated instead (see
    // InvalidParamsTranslatingTool). The replaced-symbol reading sits inside it, so the tool it
    // runs is still the one whose argument errors and faults are translated.
    private static void WrapToolsWithInvalidParamsTranslation(IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.IsKeyedService || descriptor.ServiceType != typeof(McpServerTool))
            {
                continue;
            }

            var inner = descriptor;
            services[i] = ServiceDescriptor.Describe(
                typeof(McpServerTool),
                provider => new InvalidParamsTranslatingTool(
                    new ReplacedListingTool(
                        ResolveInner(provider, inner),
                        provider.GetRequiredService<ILogger<ReplacedListingTool>>()
                    ),
                    provider.GetRequiredService<ILogger<InvalidParamsTranslatingTool>>(),
                    provider.GetService<IHttpContextAccessor>()
                ),
                descriptor.Lifetime
            );
        }
    }

    private static McpServerTool ResolveInner(
        IServiceProvider provider,
        ServiceDescriptor descriptor
    )
    {
        if (descriptor.ImplementationInstance is McpServerTool instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (McpServerTool)descriptor.ImplementationFactory(provider);
        }

        return (McpServerTool)
            ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType);
    }
}
