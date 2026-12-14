using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The units one filer's series is stated in. They settle a date one filing states under one tag in two currencies:
/// the one most of that filing's figures are in, then most of the series', then the first by name. So a loan's own
/// currency (Ingersoll Rand, 31 December 2021: 590.6M EUR beside 2,778.1M USD of LongTermDebt) or a translation of the
/// newest year never reads a date, nor does the currency a filer reports in since. A reader of one period builds them
/// from all the filing's rows, as one tag's two figures alone leave the choice to their names.
/// </summary>
public sealed class SeriesUnits
{
    private readonly ILookup<(string AccessionNumber, string Unit), int> _ofFiling;
    private readonly ILookup<string, int> _ofSeries;

    public SeriesUnits(IEnumerable<FinancialFact> series)
        : this(
            series
                .GroupBy(f => (f.AccessionNumber, f.Unit))
                .Select(g => (g.Key.AccessionNumber, g.Key.Unit, g.Count()))
                .ToList()
        ) { }

    /// <summary>The units of rows counted per filing, for a reader that does not hold them.</summary>
    public SeriesUnits(IReadOnlyCollection<(string AccessionNumber, string Unit, int Count)> counts)
    {
        _ofFiling = counts.ToLookup(c => (c.AccessionNumber, c.Unit), c => c.Count);
        _ofSeries = counts.ToLookup(c => c.Unit, c => c.Count);
    }

    /// <summary>Orders figures that <paramref name="ranked"/> leaves equal.</summary>
    public IOrderedEnumerable<FinancialFact> Settle(IOrderedEnumerable<FinancialFact> ranked) =>
        ranked
            .ThenByDescending(f => _ofFiling[(f.AccessionNumber, f.Unit)].Sum())
            .ThenByDescending(f => _ofSeries[f.Unit].Sum())
            .ThenBy(f => f.Unit, StringComparer.Ordinal);
}
