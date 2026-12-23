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
}
