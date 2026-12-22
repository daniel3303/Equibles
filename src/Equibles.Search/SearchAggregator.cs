using Equibles.Search.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Search;

/// <summary>
/// Fans a query out to every registered <see cref="ISearchProvider"/> and returns the non-empty
/// groups ordered for display. Each provider runs in its own DI scope so providers execute in
/// parallel safely — the request-scoped <c>EquiblesFinancialDbContext</c> is not concurrency-safe, so they
/// cannot share one. A provider that throws or exceeds <see cref="ProviderTimeout"/> is logged and
/// dropped; one slow or broken module never breaks the results page.
/// </summary>
public class SearchAggregator
{
    private static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SearchAggregator> _logger;

    public SearchAggregator(IServiceScopeFactory scopeFactory, ILogger<SearchAggregator> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<List<SearchResultGroup>> Search(
        string query,
        int maxPerProvider,
        CancellationToken cancellationToken,
        SearchSort sortBy = SearchSort.Relevance,
        DateOnly? dateFrom = null,
        DateOnly? dateTo = null
    )
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        // Discover the concrete provider types once, then resolve each by type identity inside its
        // own scope. Mapping by Type — not by positional index across two separate GetServices
        // enumerations — stays correct under decorators, conditional or reordered registration.
        List<Type> providerTypes;
        using (var probeScope = _scopeFactory.CreateScope())
        {
            providerTypes = probeScope
                .ServiceProvider.GetServices<ISearchProvider>()
                .Select(provider => provider.GetType())
                .Distinct()
                .ToList();
        }

        var request = new SearchRequest
        {
            Query = query.Trim(),
            MaxPerProvider = maxPerProvider,
            SortBy = sortBy,
            DateFrom = dateFrom,
            DateTo = dateTo,
        };

        var groups = await Task.WhenAll(
            providerTypes.Select(providerType =>
                RunProvider(providerType, request, cancellationToken)
            )
        );

        return groups
            .Where(group => group.Hits.Count > 0)
            .Select(group => SortHits(group, sortBy))
            .OrderBy(group => group.Order)
            .ThenBy(group => group.Category ?? string.Empty, StringComparer.Ordinal)
            .ToList();
    }

    // Reorders a group's hits per the requested sort. Relevance keeps the provider's own ranking
    // (providers return hits already scored); Name is a stable, case-insensitive title sort; Date
    // is newest-first with undated hits sinking to the bottom in their original order.
    private static SearchResultGroup SortHits(SearchResultGroup group, SearchSort sortBy)
    {
        if (sortBy == SearchSort.Name)
        {
            group.Hits = group
                .Hits.OrderBy(hit => hit.Title ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else if (sortBy == SearchSort.Date)
        {
            // OrderByDescending sorts a null DateOnly? last, and is stable — so undated groups
            // (e.g. Stocks) keep their relevance order, and dated hits sharing a date do too.
            group.Hits = group.Hits.OrderByDescending(hit => hit.Date).ToList();
        }

        return group;
    }

    private async Task<SearchResultGroup> RunProvider(
        Type providerType,
        SearchRequest request,
        CancellationToken cancellationToken
    )
    {
        // Released by ReleaseWhenSettled, never while the provider may still use its scope.
        var scope = _scopeFactory.CreateScope();
        var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<SearchResultGroup> searchTask = null;

        try
        {
            var provider = scope
                .ServiceProvider.GetServices<ISearchProvider>()
                .First(candidate => candidate.GetType() == providerType);
            timeoutSource.CancelAfter(ProviderTimeout);

            searchTask = provider.Search(request, timeoutSource.Token);
            // Backstop: a provider that ignores the token still cannot stall the page.
            var completed = await Task.WhenAny(
                searchTask,
                Task.Delay(ProviderTimeout, timeoutSource.Token)
            );

            if (completed != searchTask)
            {
                // The wait also ends when the caller leaves, which is no time-out.
                if (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Search provider {Provider} timed out after {Timeout}s; group omitted",
                        providerType.Name,
                        ProviderTimeout.TotalSeconds
                    );
                }
                return Empty;
            }

            return await searchTask ?? Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The visitor searched again or left: nothing failed, so nothing is logged.
            return Empty;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Search provider {Provider} failed for query {Query}; group omitted",
                providerType.Name,
                SanitizeForLog(request.Query)
            );
            return Empty;
        }
        finally
        {
            ReleaseWhenSettled(searchTask, scope, timeoutSource);
        }
    }

    // An abandoned provider can still be reading through its scope's DbContext; disposing the
    // scope then returns a connection that is mid-read to the pool, corrupting the next borrower.
    private static void ReleaseWhenSettled(
        Task searchTask,
        IServiceScope scope,
        CancellationTokenSource timeoutSource
    )
    {
        if (searchTask == null || searchTask.IsCompleted)
        {
            Release(scope, timeoutSource);
            return;
        }

        searchTask.ContinueWith(
            settled =>
            {
                _ = settled.Exception;
                Release(scope, timeoutSource);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private static void Release(IServiceScope scope, CancellationTokenSource timeoutSource)
    {
        try
        {
            scope.Dispose();
        }
        finally
        {
            timeoutSource.Dispose();
        }
    }

    // Strips control characters (notably CR/LF) from the user-supplied query so a crafted
    // search term cannot inject forged lines into the rendered Serilog console/file output.
    private static string SanitizeForLog(string value) =>
        new string(value.Where(character => !char.IsControl(character)).ToArray());

    // Empty (no-hit) sentinel — RunProvider never returns null, so the ordering step downstream
    // cannot NRE and the filter in Search drops degraded providers uniformly.
    private static SearchResultGroup Empty => new();
}
