namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A successor registrant's handover, with the CUSIP it released when it released one.</summary>
public sealed record RegistrantSuccession(DateOnly HandoverOn, string ReleasedCusip);
