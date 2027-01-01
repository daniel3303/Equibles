using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Persists the registrant facts EDGAR's header and filing index state: incorporation and
/// business-address codes, the periodic-report file number, and any business development
/// company election or withdrawal. The recent list comes with the submissions header at no
/// extra cost. A filer EDGAR never classified by industry (no SIC), whose recent list shows no
/// election, has its archived pages read once for the election forms; SIC only chooses where
/// to look, the filing alone decides. A failed archive read still dates the profile, so it
/// cannot lead the refresh queue every cycle; the next read of the header retries it.
/// </summary>
[Service]
public class SecRegistrantProfileReader(
    ISecEdgarClient secEdgarClient,
    EquityIdentityManager identityManager,
    ILogger<SecRegistrantProfileReader> logger
)
{
    public async Task Store(
        EquityIssuer company,
        CompanyMetadata metadata,
        CancellationToken cancellationToken = default
    )
    {
        var election = metadata.BdcElectionFiledOn;
        var withdrawal = metadata.BdcWithdrawalFiledOn;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // The history date is recorded once: rewriting it every read would save every filer daily.
        DateOnly? historyReadOn =
            metadata.HasArchivedFilings || company.BdcHistoryReadOn != null ? null : today;

        if (
            metadata.HasArchivedFilings
            && election == null
            && company.BdcHistoryReadOn == null
            && string.IsNullOrWhiteSpace(metadata.Sic)
        )
        {
            try
            {
                var history = await secEdgarClient.GetCompanyFilings(
                    company.Cik,
                    cancellationToken: cancellationToken
                );
                election = SecRegistrantFilings.LatestBdcElection(history);
                withdrawal = SecRegistrantFilings.LatestBdcWithdrawal(history);
                historyReadOn = today;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not read the archived filing history of {Ticker} (CIK: {Cik}) for business development company elections",
                    (company.Presentation?.Listing?.Ticker ?? company.Cik),
                    company.Cik
                );
            }
        }

        await identityManager.SetSecRegistrantProfile(
            company,
            metadata.StateOfIncorporation,
            metadata.BusinessStateOrCountry,
            metadata.PeriodicReportFileNumber,
            election,
            withdrawal,
            historyReadOn,
            today
        );
    }
}
