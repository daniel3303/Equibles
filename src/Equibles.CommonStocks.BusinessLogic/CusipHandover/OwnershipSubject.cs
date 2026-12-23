namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// A company that Schedule 13D and 13G filings for one CUSIP name as the issuer. The CIK carries no
/// leading zeros.
/// </summary>
public sealed record OwnershipSubject(string IssuerCik, int Filers, int Filings);
