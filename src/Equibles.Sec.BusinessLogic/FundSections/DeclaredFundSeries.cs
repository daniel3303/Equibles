namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>One fund a filing's own header says it covers.</summary>
public sealed record DeclaredFundSeries(
    string SeriesId,
    string Name,
    IReadOnlyList<DeclaredFundClass> Classes
);
