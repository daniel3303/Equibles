using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Equibles.Search;
using Equibles.Search.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.UnitTests.Search;

// A visitor who searches again or leaves cancels every running provider. Only a provider that failed or ran out of time
// is worth a warning.
public class SearchAggregatorCallerLeftTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_TheCallerLeft_WarnsOfNothing(bool providerListens)
    {
        using var left = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var warnings = await Warnings(
            token =>
                Task.Delay(
                    TimeSpan.FromMilliseconds(500),
                    providerListens ? token : CancellationToken.None
                ),
            left.Token
        );

        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Search_TheProviderBrokeAsTheCallerLeft_StillWarns()
    {
        using var left = new CancellationTokenSource();

        var warnings = await Warnings(
            _ =>
            {
                left.Cancel();
                throw new InvalidOperationException("provider down");
            },
            left.Token
        );

        warnings.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
    }

    private static async Task<List<Exception>> Warnings(
        Func<CancellationToken, Task> search,
        CancellationToken cancellationToken
    )
    {
        var log = new WarningLog();
        var services = new ServiceCollection();
        services.AddScoped<ISearchProvider>(_ => new Provider(search));
        var aggregator = new SearchAggregator(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            log
        );

        (await aggregator.Search("query", 5, cancellationToken)).Should().BeEmpty();
        return log.Warnings;
    }

    private sealed class Provider(Func<CancellationToken, Task> search) : ISearchProvider
    {
        public string Category => "Provider";

        public int Order => 0;

        public async Task<SearchResultGroup> Search(
            SearchRequest request,
            CancellationToken cancellationToken
        )
        {
            await search(cancellationToken);
            return new SearchResultGroup { Category = Category, Order = Order };
        }
    }

    // Holds each warning's exception; a time-out carries none.
    private sealed class WarningLog : ILogger<SearchAggregator>
    {
        public List<Exception> Warnings { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Add(exception);
        }
    }
}
