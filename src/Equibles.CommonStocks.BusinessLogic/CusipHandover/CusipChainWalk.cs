namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Follows a number of one issuer to the one that took over from it, and on from there, by the
/// settlement days of the fails archive. How many filers hold a number decides nothing.
/// </summary>
public sealed class CusipChainWalk
{
    private const int WindowDays = CusipHandoverRule.WindowDays;

    // Guards against numbers that hand over to each other within one window.
    private const int MaximumHops = 12;

    private readonly CusipSpanArchive _archive;
    private readonly string _mainSymbol;
    private readonly string _mainCusip;
    private readonly HashSet<string> _known;

    /// <param name="mainSymbol">The issuer's main symbol as the archive spells it.</param>
    /// <param name="known">The numbers the issuer holds or is offered; the walk leads to no other.</param>
    public CusipChainWalk(
        CusipSpanArchive archive,
        string mainSymbol,
        string mainCusip,
        IEnumerable<string> known
    )
    {
        _archive = archive;
        _mainSymbol = mainSymbol;
        _mainCusip = mainCusip;
        _known = known.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Whether this number belongs to the set through which the walk may pass.</summary>
    public bool Knows(string cusip) => _known.Contains(cusip);

    /// <summary>Whether the archive pairs the number with the symbol, so that a walk can start there.</summary>
    public bool CanStart(string cusip, string symbol) =>
        _archive.OfCusip(cusip).Any(span => span.Symbol == symbol);

    /// <summary>The last day of a number's stretch from one symbol, a rename of the same number included.</summary>
    public DateOnly LastSettledOn(string cusip, string symbol) => End(cusip, symbol).Last;

    /// <summary>A number and those that replace it in turn, each beginning after the one before.</summary>
    /// <param name="next">The stretch to start with; null gives an empty chain.</param>
    public List<ChainedCusip> From(CusipSpan next)
    {
        var chain = new List<ChainedCusip>();
        while (
            next != null
            && chain.Count <= MaximumHops
            && (chain.Count == 0 || next.First > chain[^1].StartsOn)
        )
        {
            chain.Add(new ChainedCusip(next.Cusip, next.First));
            next = Next(next.Cusip, next.Symbol);
        }
        return chain;
    }

    /// <summary>A stored chain with the numbers that replaced its last one since.</summary>
    public List<ChainedCusip> Extend(IReadOnlyList<ChainedCusip> chain)
    {
        var last = chain[^1];
        var span = _archive.OfCusip(last.Cusip).FirstOrDefault(row => row.First == last.StartsOn);
        return [.. chain, .. From(span).Skip(1)];
    }

    /// <summary>
    /// The stretch that takes over: under the main symbol first, then under a symbol the number ended
    /// with, then another number of the issuer that begins where this one ends. The last kind follows
    /// a change of symbol and number on one day.
    /// </summary>
    public CusipSpan Next(string cusip, string symbol)
    {
        var (last, lastSymbol) = End(cusip, symbol);
        var line = _archive
            .OfCusip(cusip)
            .Where(span => span.Last >= last.AddDays(-WindowDays))
            .Select(span => span.Symbol)
            .Append(lastSymbol)
            .Append(symbol)
            .ToHashSet(StringComparer.Ordinal);
        return line.Append(_mainSymbol)
            .Distinct()
            .SelectMany(_archive.OfSymbol)
            .Concat(_known.SelectMany(_archive.OfCusip))
            .Where(span =>
                span.Cusip != cusip
                && _known.Contains(span.Cusip)
                && Math.Abs(span.First.DayNumber - last.DayNumber) <= WindowDays
                && _archive.OfCusip(span.Cusip)[0].First >= last.AddDays(-WindowDays)
            )
            .OrderBy(span =>
                span.Symbol == _mainSymbol ? 0
                : line.Contains(span.Symbol) ? 1
                : span.Cusip == _mainCusip ? 2
                : 3
            )
            .ThenBy(span => span.First)
            .ThenBy(span => span.Cusip, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private (DateOnly Last, string Symbol) End(string cusip, string symbol)
    {
        var spans = _archive.OfCusip(cusip);
        var last = spans.Where(span => span.Symbol == symbol).Max(span => span.Last);
        while (
            spans
                .Where(span => span.First <= last.AddDays(WindowDays) && span.Last > last)
                .MaxBy(span => span.Last)
                is { } later
        )
            (last, symbol) = (later.Last, later.Symbol);
        return (last, symbol);
    }
}
