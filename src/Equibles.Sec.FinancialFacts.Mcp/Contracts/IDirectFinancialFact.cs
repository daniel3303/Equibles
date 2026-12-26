using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Mcp.Contracts;

/// <summary>
/// A host's explicit, standalone observation. It is never a statement alias or a fallback.
/// The host owns the rows, including their units and qualifications, so a chart or split
/// adjustment cannot silently reinterpret them. Only an otherwise unknown key can opt in.
/// </summary>
public interface IDirectFinancialFact
{
    string Key { get; }

    Task<string> History(
        EquityIssuer issuer,
        DocumentType form,
        DateOnly? from,
        DateOnly? to,
        SecFiscalPeriod? period,
        int limit,
        bool original
    );

    Task<string> Compare(
        IReadOnlyList<string> tickers,
        int year,
        SecFiscalPeriod period,
        bool calendar
    );
}
