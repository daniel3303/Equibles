namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>The fields one XBRL context of a cover page states with different values, so no value of theirs is proof.</summary>
[Flags]
public enum CoverFieldConflict
{
    None = 0,
    Title = 1,
    TradingSymbol = 2,
    ExchangeName = 4,
    ShareCount = 8,
}
