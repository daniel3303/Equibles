using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Mcp.Helpers;

/// <summary>
/// Shared parsing of free-text MCP tool arguments into FinancialFacts domain
/// types, so every tool accepts the same spellings.
/// </summary>
public static class FactArgs
{
    /// <param name="halfYears">Whether the tool can answer for a half-year, H1 or H2.</param>
    public static bool TryParsePeriod(
        string value,
        out SecFiscalPeriod period,
        bool halfYears = false
    )
    {
        switch (value?.Trim().ToUpperInvariant())
        {
            case "H1" when halfYears:
                period = SecFiscalPeriod.H1;
                return true;
            case "H2" when halfYears:
                period = SecFiscalPeriod.H2;
                return true;
            case "FY":
            case "FULLYEAR":
            case "ANNUAL":
                period = SecFiscalPeriod.FullYear;
                return true;
            case "Q1":
                period = SecFiscalPeriod.Q1;
                return true;
            case "Q2":
                period = SecFiscalPeriod.Q2;
                return true;
            case "Q3":
                period = SecFiscalPeriod.Q3;
                return true;
            case "Q4":
                period = SecFiscalPeriod.Q4;
                return true;
            default:
                period = default;
                return false;
        }
    }
}
