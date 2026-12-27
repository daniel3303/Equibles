namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What a proven verdict says about the number that followed the one it judged.</summary>
/// <param name="Symbol">The former symbol it was judged under, as the archive spells it.</param>
/// <param name="NextCusip">Null when only dates join the two symbols.</param>
public sealed record CusipHandoverHop(
    string Symbol,
    string NextCusip,
    DateOnly? NextStartsOn,
    DateOnly? LastSettledOn = null
);
