namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One filed version of a figure for an exact period, as <see cref="FilingVintage"/> weighs it.
/// <see cref="SourceRank"/> is <see cref="FinancialFactSourcePriority"/>.Rank
/// of the version's form: a periodic report outranks a release or a proxy stating the same span.
/// </summary>
public interface IFiledPeriod
{
    DateOnly PeriodStart { get; }
    DateOnly PeriodEnd { get; }
    decimal Value { get; }
    DateOnly FiledDate { get; }
    int SourceRank { get; }

    /// <summary>
    /// How far the figure's printed digits may put it from the amount it states: half a cent, which only
    /// a per-share figure notices, and more once that figure is restated onto a later split basis.
    /// </summary>
    decimal Rounding => 0.005m;
}
