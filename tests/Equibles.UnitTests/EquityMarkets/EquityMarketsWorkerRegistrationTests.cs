using System.Net;
using Equibles.EquityMarkets.HostedService.Configuration;
using Equibles.EquityMarkets.HostedService.Extensions;
using Equibles.Integrations.Bme;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Euronext;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gpw;
using Equibles.Integrations.Lse;
using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;
using Equibles.Integrations.Xetra;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.UnitTests.EquityMarkets;

public class EquityMarketsWorkerRegistrationTests
{
    // Typed-client activation needs exactly one applicable constructor; a second one leaves the client
    // unresolvable and every directory tick faulting, so each source client is resolved here.
    [Theory]
    [InlineData(typeof(GleifIdentityClient))]
    [InlineData(typeof(EuronextDirectoryClient))]
    [InlineData(typeof(XetraInstrumentListClient))]
    [InlineData(typeof(NasdaqNordicClient))]
    [InlineData(typeof(NasdaqNordicNoticeClient))]
    [InlineData(typeof(BmeClient))]
    [InlineData(typeof(GpwClient))]
    [InlineData(typeof(LseInstrumentListClient))]
    [InlineData(typeof(EsmaFirdsClient))]
    [InlineData(typeof(FcaFirdsClient))]
    public void EverySourceClient_ResolvesAsATypedHttpClient(Type client)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEquityMarketsWorker();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService(client).Should().BeOfType(client);
    }

    // The host leaves an HTTP/1.1 request unanswered, so each Nordic directory pass timed out.
    [Fact]
    public async Task TheNordicDirectoryIsAskedOverHttp2()
    {
        var host = new VersionRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEquityMarketsWorker();
        services
            .AddHttpClient(nameof(NasdaqNordicClient))
            .ConfigurePrimaryHttpMessageHandler(() => host);
        await using var provider = services.BuildServiceProvider();

        var read = () =>
            provider
                .GetRequiredService<NasdaqNordicClient>()
                .GetShares(NasdaqNordicMarket.Stockholm, NasdaqNordicCategory.MainMarket);

        await read.Should().ThrowAsync<HttpRequestException>();
        host.Asked.Should().Be(HttpVersion.Version20);
    }

    private sealed class VersionRecorder : HttpMessageHandler
    {
        public Version Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Asked = request.Version;
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }
            );
        }
    }

    [Fact]
    public void TheGleifIsinLookupRunsAsAHostedWorker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEquityMarketsWorker();
        services
            .Should()
            .Contain(descriptor =>
                descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                && descriptor.ImplementationType
                    == typeof(Equibles.EquityMarkets.HostedService.IsinLegalEntityLookupWorker)
            );
        using var provider = services.BuildServiceProvider();
        provider
            .GetRequiredService<Equibles.EquityMarkets.BusinessLogic.Directory.IsinLegalEntityLookupImporter>()
            .Should()
            .NotBeNull();
    }

    [Theory]
    [InlineData(typeof(Equibles.EquityMarkets.HostedService.EquityMarketDirectoryWorker))]
    [InlineData(typeof(Equibles.EquityMarkets.HostedService.NordicNoticeWorker))]
    public async Task TheDirectoryWorkers_AreHostedAndResolve(Type worker)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEquityMarketsWorker();
        services
            .Should()
            .Contain(descriptor =>
                descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                && descriptor.ImplementationType == worker
            );
        await using var provider = services.BuildServiceProvider();
        ActivatorUtilities.CreateInstance(provider, worker).Should().BeOfType(worker);
    }

    // A deployment can still set NordicNoticeAddresses, which named notices to read before the search could be paged.
    [Fact]
    public void ASettingThatIsNoLongerRead_DoesNoHarm()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string>
                {
                    ["EquityMarketsScraper:NordicNoticeAddresses:0"] =
                        "https://view.news.eu.nasdaq.com/view?id=b1&lang=en",
                    ["EquityMarketsScraper:DirectoryRetryIntervalMinutes"] = "20",
                }
            )
            .Build();

        configuration
            .GetSection("EquityMarketsScraper")
            .Get<EquityMarketsScraperOptions>()
            .DirectoryRetryIntervalMinutes.Should()
            .Be(20);
    }

    [Fact]
    public void TheShareClassLookupRunsAsAHostedWorker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEquityMarketsWorker();
        services
            .Should()
            .Contain(descriptor =>
                descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                && descriptor.ImplementationType
                    == typeof(Equibles.EquityMarkets.HostedService.IsinShareClassLookupWorker)
            );
        using var provider = services.BuildServiceProvider();
        provider
            .GetRequiredService<Equibles.EquityMarkets.BusinessLogic.Directory.IsinShareClassLookupImporter>()
            .Should()
            .NotBeNull();
    }
}
