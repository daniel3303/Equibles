using Equibles.Sec.BusinessLogic.Embeddings;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// The vector of one search's query, asked for on first use and once at most: every ranking of the search shares the
/// answer. A request that failed, ran out of time or gave nothing is not repeated, and later readers get null.
/// </summary>
internal sealed class QueryVector(IEmbeddingClient client, string query)
{
    private bool _asked;
    private float[] _vector;

    public async Task<float[]> Get(CancellationToken cancellationToken)
    {
        if (_asked)
            return _vector;
        _asked = true;
        _vector = await client.GenerateEmbedding(query, cancellationToken);
        return _vector;
    }
}
