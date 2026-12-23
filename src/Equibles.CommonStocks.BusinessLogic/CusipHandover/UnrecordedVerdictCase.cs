namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A candidate number (<see cref="UnrecordedCusipRule"/>) with what is known of its holders.</summary>
/// <param name="Symbol">The symbol the number is judged under.</param>
/// <param name="OldClass">The class the number reads as.</param>
/// <param name="Holders">Null while the archives are not read whole for the number and the next one.</param>
public sealed record UnrecordedVerdictCase(
    Guid IssuerId,
    string Cusip,
    string Symbol,
    CusipClassReading OldClass,
    UnrecordedHolders Holders
);
