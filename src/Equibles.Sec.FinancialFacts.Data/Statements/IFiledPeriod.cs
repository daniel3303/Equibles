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

    /// <summary>The filing; null where a reader does not carry it, and then its filing date stands for it.</summary>
    string AccessionNumber => null;

    /// <summary>
    /// Whether the filing is an annual report as first filed, not its amendment. False where a reader does
    /// not say, so nothing it holds is read as first filed (<see cref="FirstFiledFourthQuarter"/>).
    /// </summary>
    bool IsOriginalAnnualReport => false;
}
