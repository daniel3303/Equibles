namespace Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;

/// <summary>
/// The annual histories an <see cref="IAnnualFinancialFactsReader"/> states for one issuer. A metric absent from the
/// reading is not overridden: the tools read its facts. A metric present is the issuer's complete annual history:
/// its figures replace every annual row the tools would read, a year it leaves out is withheld, and an empty history
/// withholds every year. A withheld year is never refilled from another concept, dimension or lower-ranked fact.
/// Quarters are never overridden.
/// </summary>
public sealed class AnnualFactsReading
{
    private readonly Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>> _histories;

    public AnnualFactsReading(
        IReadOnlyDictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>> histories
    )
    {
        ArgumentNullException.ThrowIfNull(histories);
        _histories = histories.ToDictionary(
            entry => entry.Key,
            entry =>
                (IReadOnlyList<AnnualFact>)
                    Array.AsReadOnly(
                        (
                            entry.Value
                            ?? throw new ArgumentException(
                                $"{entry.Key} has no history; leave it out instead.",
                                nameof(histories)
                            )
                        ).ToArray()
                    )
        );
    }

    /// <summary>A reading that overrides no metric.</summary>
    public static AnnualFactsReading None { get; } =
        new(new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>());

    /// <summary>The metrics this reading states.</summary>
    public IReadOnlyCollection<AnnualFactsMetric> Metrics => _histories.Keys;

    public bool Overrides(AnnualFactsMetric metric) => _histories.ContainsKey(metric);

    /// <summary>The metric's complete annual history; null where the reading does not override it.</summary>
    public IReadOnlyList<AnnualFact> History(AnnualFactsMetric metric) =>
        _histories.GetValueOrDefault(metric);
}
