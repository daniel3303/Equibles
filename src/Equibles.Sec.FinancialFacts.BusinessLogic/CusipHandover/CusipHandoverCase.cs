namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>
/// One number an issuer holds under a symbol other than its main one. Claims come from the
/// listed-CUSIP table; the others sit on a security that is not the main one.
/// </summary>
public sealed record CusipHandoverCase(
    Guid IssuerId,
    string ListedTicker,
    string Cusip,
    bool IsClaim
);
