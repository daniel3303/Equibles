namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>Every span of the fails archive, read by number and by symbol.</summary>
public sealed class CusipSpanArchive
{
    private readonly Dictionary<string, List<CusipSpan>> _byCusip = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CusipSpan>> _bySymbol = new(StringComparer.Ordinal);

    public CusipSpanArchive(IEnumerable<CusipSpan> spans)
    {
        foreach (
            var span in spans
                .OrderBy(span => span.First)
                .ThenBy(span => span.Cusip, StringComparer.Ordinal)
                .ThenBy(span => span.Symbol, StringComparer.Ordinal)
        )
        {
            Add(_byCusip, span.Cusip, span);
            Add(_bySymbol, span.Symbol, span);
        }
    }

    /// <summary>Every number the archive pairs with a symbol.</summary>
    public IReadOnlyCollection<string> Cusips => _byCusip.Keys;

    public IReadOnlyList<CusipSpan> OfCusip(string cusip) =>
        cusip != null && _byCusip.TryGetValue(cusip, out var spans) ? spans : [];

    public IReadOnlyList<CusipSpan> OfSymbol(string symbol) =>
        symbol != null && _bySymbol.TryGetValue(symbol, out var spans) ? spans : [];

    private static void Add(Dictionary<string, List<CusipSpan>> index, string key, CusipSpan span)
    {
        if (!index.TryGetValue(key, out var spans))
            index[key] = spans = [];
        spans.Add(span);
    }
}
