using System.Reflection;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Polly;
using Xunit;

namespace Equibles.UnitTests.Sec;

public class DocumentScraperBuildRetryPipelineHostStopTests
{
    [Fact(Timeout = 60000)]
    public async Task BuildRetryPipeline_HostStopCancellation_IsNotRetried()
    {
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var scraper = new DocumentScraper(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ICompanySyncService>(),
            Substitute.For<IFilingDiscoveryService>(),
            new List<IFilingProcessor>(),
            Options.Create(new DocumentScraperOptions()),
            Options.Create(new WorkerOptions()),
            Substitute.For<ILogger<DocumentScraper>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            lifetime
        );
        var pipeline = (ResiliencePipeline)
            typeof(DocumentScraper)
                .GetMethod("BuildRetryPipeline", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(scraper, [])!;
        var attempts = 0;

        var act = async () =>
            await pipeline.ExecuteAsync(
                async (CancellationToken _) =>
                {
                    attempts++;
                    await Task.Yield();
                    throw new OperationCanceledException(stopping.Token);
                },
                CancellationToken.None
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(1);
    }
}
