namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>
/// The fields of a cover statement that are no proof: contexts that say the same thing state them with different
/// values, or the tag is not valid XBRL.
/// </summary>
[Flags]
public enum CoverFieldConflict
{
    None = 0,
    Title = 1,
    TradingSymbol = 2,
    ExchangeName = 4,
    ShareCount = 8,
}
