using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The units one filer's series is stated in. They settle a date one filing states under one tag in two currencies:
/// the one most of that filing's figures are in, then most of the series', then the first by name. So a loan's own
/// currency (Ingersoll Rand, 31 December 2021: 590.6M EUR beside 2,778.1M USD of LongTermDebt) or a translation of the
/// newest year never reads a date, nor does the currency a filer reports in since.
/// </summary>
internal sealed class SeriesUnits
{
    private readonly ILookup<(string AccessionNumber, string Unit), FinancialFact> _ofFiling;
    private readonly ILookup<string, FinancialFact> _ofSeries;

    internal SeriesUnits(IReadOnlyCollection<FinancialFact> series)
    {
        _ofFiling = series.ToLookup(f => (f.AccessionNumber, f.Unit));
        _ofSeries = series.ToLookup(f => f.Unit);
    }

    /// <summary>Orders figures that <paramref name="ranked"/> leaves equal.</summary>
    internal IOrderedEnumerable<FinancialFact> Settle(IOrderedEnumerable<FinancialFact> ranked) =>
        ranked
            .ThenByDescending(f => _ofFiling[(f.AccessionNumber, f.Unit)].Count())
            .ThenByDescending(f => _ofSeries[f.Unit].Count())
            .ThenBy(f => f.Unit, StringComparer.Ordinal);
}
