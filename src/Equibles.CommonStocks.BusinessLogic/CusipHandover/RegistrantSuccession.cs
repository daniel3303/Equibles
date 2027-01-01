namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A successor registrant's handover, with the CUSIP it released when it released one.</summary>
/// <param name="SuccessorCik">The CIK it files under since, without leading zeros.</param>
public sealed record RegistrantSuccession(
    DateOnly HandoverOn,
    string ReleasedCusip,
    string SuccessorCik = null
);
