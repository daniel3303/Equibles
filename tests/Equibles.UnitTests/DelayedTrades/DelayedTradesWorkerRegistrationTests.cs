using Equibles.DelayedTrades.BusinessLogic.SessionResults;
using Equibles.DelayedTrades.HostedService.Extensions;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Euronext.DelayedTrades;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gpw.SessionResults;
using Equibles.Integrations.Xetra.DelayedTrades;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.UnitTests.DelayedTrades;

public class DelayedTradesWorkerRegistrationTests
{
    // Each typed client must resolve, and the source seam must find one under every source key the catalog names.
    [Fact]
    public void EverySource_ResolvesAsATypedClientAndThroughTheSeam()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDelayedTradesWorker();
        using var provider = services.BuildServiceProvider();

        provider
            .GetRequiredService<EuronextDelayedTradeSource>()
            .Should()
            .BeOfType<EuronextDelayedTradeSource>();
        provider
            .GetRequiredService<XetraDelayedTradeSource>()
            .Should()
            .BeOfType<XetraDelayedTradeSource>();
        var sources = provider.GetServices<IDelayedTradeSource>().ToList();
        sources.Select(source => source.SourceKey).Should().BeEquivalentTo(["euronext", "xetra"]);
        sources
            .OfType<IIncrementalDelayedTradeSource>()
            .Should()
            .ContainSingle()
            .Which.SourceKey.Should()
            .Be("xetra");
        EquityMarketCatalog
            .All.Select(market => market.DelayedTradeSource)
            .Where(key => key != null)
            .Distinct()
            .Should()
            .BeSubsetOf(sources.Select(source => source.SourceKey));
        provider
            .GetRequiredService<GpwSessionResultsSource>()
            .Should()
            .BeOfType<GpwSessionResultsSource>();
        // The closed-date sweep's once-a-day memory must outlive the per-pass scope the repair service lives in.
        using (var first = provider.CreateScope())
        using (var second = provider.CreateScope())
            first
                .ServiceProvider.GetRequiredService<SessionResultsSweepState>()
                .Should()
                .BeSameAs(second.ServiceProvider.GetRequiredService<SessionResultsSweepState>());
        var sessionResults = provider.GetServices<ISessionResultsSource>().ToList();
        EquityMarketCatalog
            .All.Select(market => market.SessionResultsSource)
            .Where(key => key != null)
            .Distinct()
            .Should()
            .NotBeEmpty()
            .And.BeSubsetOf(sessionResults.Select(source => source.SourceKey));
        // A retired-line source serves both the session tables that name a line and its per-instrument archive.
        var histories = provider.GetServices<IInstrumentHistorySource>().ToList();
        var retiredSources = EquityMarketCatalog
            .All.Select(market => market.RetiredLineSource)
            .Where(key => key != null)
            .Distinct()
            .ToList();
        retiredSources
            .Should()
            .NotBeEmpty()
            .And.BeSubsetOf(histories.Select(source => source.SourceKey))
            .And.BeSubsetOf(sessionResults.Select(source => source.SourceKey));
        provider
            .GetServices<ITerminatedLineRegister>()
            .Select(register => register.Authority)
            .Should()
            .Contain(
                EquityMarketCatalog
                    .All.Where(market => market.RetiredLineSource != null)
                    .Select(market => market.FirdsAuthority)
            );
        provider.GetRequiredService<GleifIdentityClient>().Should().NotBeNull();
    }
}
