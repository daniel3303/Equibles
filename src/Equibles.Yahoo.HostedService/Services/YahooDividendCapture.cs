using Equibles.CorporateActions.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.Yahoo.Models;

namespace Equibles.Yahoo.HostedService.Services;

internal static class YahooDividendCapture
{
    // A chart quoted in a minor unit (GBp on London) states its dividends in that unit too, while a stored
    // dividend is in major units under an ISO code, so the amount is scaled here; the capture and the
    // reconciliation's response match both read this list, so they agree on the converted amount.
    // An unknown token passes through unchanged and the capture manager refuses it.
    public static List<CapturedDividend> Map(YahooChartData chartData)
    {
        var token = chartData.SourceIdentity?.Currency;
        var resolved = EquityQuotationUnits.TryResolve(token, out var currency, out var multiplier);
        return chartData
            .Dividends.Select(dividend => new CapturedDividend
            {
                ExDate = dividend.Date,
                AmountPerShare = resolved ? dividend.Amount * multiplier : dividend.Amount,
                Currency = resolved ? currency : token,
                Source = CashDividendSource.Yahoo,
            })
            .ToList();
    }
}
