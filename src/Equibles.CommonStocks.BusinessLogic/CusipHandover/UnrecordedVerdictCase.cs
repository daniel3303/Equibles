namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A candidate number (<see cref="UnrecordedCusipRule"/>) with what is known of its holders.</summary>
/// <param name="Symbol">The symbol the number is judged under.</param>
/// <param name="OldClass">The class the number reads as.</param>
/// <param name="IsFollowed">
/// Another number of the issuer takes over, so there are holders to follow, even where the proof itself
/// reaches the main share by dates alone.
/// </param>
/// <param name="Holders">Null while the archives are not read whole for the number and the next one.</param>
public sealed record UnrecordedVerdictCase(
    Guid IssuerId,
    string Cusip,
    string Symbol,
    CusipClassReading OldClass,
    bool IsFollowed,
    UnrecordedHolders Holders
);
