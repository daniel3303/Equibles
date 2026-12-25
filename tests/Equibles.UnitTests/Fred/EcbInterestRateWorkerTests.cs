using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.HostedService.Configuration;
using Equibles.Fred.HostedService.Ecb;
using Equibles.Integrations.Fred.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Fred;

public class EcbInterestRateWorkerTests
{
    [Fact]
    public void ValidateConfiguration_WhenFredApiKeyIsMissing_ReturnsTrue()
    {
        var fredClient = Substitute.For<IFredClient>();
        fredClient.IsConfigured.Returns(false);
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IFredClient)).Returns(fredClient);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var sut = new TestableEcbInterestRateWorker(
            Substitute.For<ILogger<EcbInterestRateWorker>>(),
            scopeFactory,
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new FredScraperOptions { SleepIntervalHours = 12 })
        );

        sut.InvokeValidateConfiguration().Should().BeTrue();
        sut.InvokeWorkerName().Should().Be("ECB interest rates");
        sut.InvokeErrorSource().Should().Be(ErrorSource.FredScraper);
        sut.InvokeSleepInterval().Should().Be(TimeSpan.FromHours(12));
    }

    private sealed class TestableEcbInterestRateWorker : EcbInterestRateWorker
    {
        public TestableEcbInterestRateWorker(
            ILogger<EcbInterestRateWorker> logger,
            IServiceScopeFactory scopeFactory,
            ErrorReporter errorReporter,
            IOptions<FredScraperOptions> options
        )
            : base(logger, scopeFactory, errorReporter, options) { }

        public bool InvokeValidateConfiguration() => ValidateConfiguration();

        public string InvokeWorkerName() => WorkerName;

        public ErrorSource InvokeErrorSource() => ErrorSource;

        public TimeSpan InvokeSleepInterval() => SleepInterval;
    }
}
