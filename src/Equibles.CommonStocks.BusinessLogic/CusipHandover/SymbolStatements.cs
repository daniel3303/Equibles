namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>Who stated a trading symbol on a filing's cover page, and on which filing dates.</summary>
public sealed class SymbolStatements
{
    private readonly Dictionary<string, Dictionary<Guid, SortedSet<DateOnly>>> _dates = new(
        StringComparer.Ordinal
    );

    public void Add(string symbol, Guid issuerId, DateOnly filedOn)
    {
        if (!_dates.TryGetValue(symbol, out var issuers))
            _dates[symbol] = issuers = [];
        if (!issuers.TryGetValue(issuerId, out var dates))
            issuers[issuerId] = dates = [];
        dates.Add(filedOn);
    }

    /// <summary>The filing dates on which one issuer stated the symbol, oldest first.</summary>
    public IReadOnlyCollection<DateOnly> By(Guid issuerId, string symbol) =>
        _dates.TryGetValue(symbol, out var issuers) && issuers.TryGetValue(issuerId, out var dates)
            ? dates
            : [];

    /// <summary>The filing dates of every other issuer that stated the symbol.</summary>
    public IEnumerable<IReadOnlyCollection<DateOnly>> ByOthers(Guid issuerId, string symbol) =>
        _dates.TryGetValue(symbol, out var issuers)
            ? issuers.Where(entry => entry.Key != issuerId).Select(entry => entry.Value)
            : [];

    /// <summary>Every other issuer that stated the symbol, with its filing dates.</summary>
    public IEnumerable<(Guid IssuerId, IReadOnlyCollection<DateOnly> FiledOn)> Others(
        Guid issuerId,
        string symbol
    ) =>
        _dates.TryGetValue(symbol, out var issuers)
            ? issuers
                .Where(entry => entry.Key != issuerId)
                .Select(entry => (entry.Key, (IReadOnlyCollection<DateOnly>)entry.Value))
            : [];
}
