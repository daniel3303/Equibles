namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>
/// The date of the first report filed under the CIKs it was read for; null when none was ever filed.
/// </summary>
public sealed record FirstReportRead(IReadOnlyCollection<string> Ciks, DateOnly? On);
