using Equibles.Worker.Extensions;

namespace Equibles.Worker.Host;

internal static class WorkerHostBuilder
{
    public static HostApplicationBuilder Create(string[] args)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
        builder.Services.Configure<WorkerCycleGateOptions>(
            builder.Configuration.GetSection("WorkerCycleGate")
        );
        builder.Services.AddWorkerServices();
        return builder;
    }
}
