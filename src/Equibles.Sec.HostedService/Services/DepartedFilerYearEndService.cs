using System.Data;
using System.Net;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Recurring reconciliation: a filer the SEC scrapers stopped following (its listing no longer
/// trades) keeps the fiscal year end recorded while it was followed, and the filing scraper never
/// reads its company metadata again. While its stored annual reports are current and close on
/// another month than that year end, its EDGAR filing index is read and the year end its own
/// annual reports state is recorded; nothing else of the company record is, which after a merger
/// describes the acquirer. A corrected issuer leaves the set; one whose filing index settles
/// nothing (a transition report, a single annual report) is read again each day until it does or
/// its reports stop being current.
/// </summary>
[Service]
public class DepartedFilerYearEndService(
    ISecEdgarClient edgarClient,
    EquityIssuerRepository issuerRepository,
    DocumentRepository documentRepository,
    EquityIdentityManager identityManager,
    ILogger<DepartedFilerYearEndService> logger
)
{
    /// <summary>
    /// Reads every due filer once. False when an SEC outage ended the pass early, so the caller
    /// runs it again on its next cycle.
    /// </summary>
    public async Task<bool> Run(CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var currentSince = today.AddDays(-ReportedFiscalYearEnd.CurrentWithinDays);
        var annualReports = documentRepository
            .GetLiveDocuments()
            .Where(document =>
                document.DocumentType == DocumentType.TenK
                || document.DocumentType == DocumentType.TwentyF
                || document.DocumentType == DocumentType.FortyF
            );
        var current = await issuerRepository
            .GetDepartedSecFilers()
            .Select(issuer => new
            {
                issuer.Id,
                issuer.FiscalYearEndMonth,
                issuer.FiscalYearEndDay,
                NewestAnnualEnd = annualReports
                    .Where(document => document.EquityIssuerId == issuer.Id)
                    .Max(document => (DateOnly?)document.ReportingForDate),
            })
            .Where(issuer => issuer.NewestAnnualEnd >= currentSince)
            .ToListAsync(cancellationToken);
        // The stored reports only say who is worth a request: they hold no transition report, so
        // the filing index decides.
        var due = current
            .Where(issuer =>
                !ReportedFiscalYearEnd.ClosesOnRecordedMonth(
                    issuer.NewestAnnualEnd.Value,
                    issuer.FiscalYearEndMonth,
                    issuer.FiscalYearEndDay
                )
            )
            .Select(issuer => issuer.Id)
            .ToList();

        foreach (var id in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // One issuer tracked at a time, so each save scans only its own row.
            issuerRepository.ClearChangeTracker();
            // Loaded as a departed filer: one that relisted since the list was built is the filing
            // scraper's again.
            var issuer = await Departed(id).FirstOrDefaultAsync(cancellationToken);
            if (issuer == null)
                continue;

            CompanyMetadata metadata;
            try
            {
                metadata = await edgarClient.GetCompanyMetadata(issuer.Cik);
            }
            catch (HttpRequestException exception)
                when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                continue;
            }
            catch (Exception exception)
                when (exception is HttpRequestException or TaskCanceledException
                    && !cancellationToken.IsCancellationRequested
                )
            {
                logger.LogInformation(
                    exception,
                    "SEC unavailable while reading departed filers' year ends; resuming next cycle"
                );
                return false;
            }

            // A reply naming another CIK lists another registrant's reports.
            if (
                metadata == null
                || CikNormalizer.Canonicalize(metadata.FilerCik)
                    != CikNormalizer.Canonicalize(issuer.Cik)
            )
                continue;

            var (recordedMonth, recordedDay, cik) = (
                issuer.FiscalYearEndMonth,
                issuer.FiscalYearEndDay,
                issuer.Cik
            );
            var chosen = ReportedFiscalYearEnd.ChooseFromReportsAlone(
                metadata.AnnualReportPeriodEnds,
                metadata.TransitionAnnualReportPeriodEnds,
                metadata.QuarterlyReportPeriodEnds,
                recordedMonth,
                recordedDay,
                today
            );
            if (chosen is not { } yearEnd)
                continue;

            // Written under the issuer's write lock, as company sync writes it: the request waited
            // on the shared rate limiter, and a relisting, another CIK or another year end
            // committed since leaves the issuer to the next pass or to the filing scraper.
            await using var transaction = await issuerRepository.CreateTransaction(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            var locked = await issuerRepository.GetForUpdate(id, cancellationToken);
            if (
                locked == null
                || locked.Cik != cik
                || locked.FiscalYearEndMonth != recordedMonth
                || locked.FiscalYearEndDay != recordedDay
                || !await Departed(id).AnyAsync(cancellationToken)
            )
                continue;

            logger.LogInformation(
                "Departed filer {Cik} is recorded with fiscal year end month {Recorded}; its annual reports close on {Month}-{Day}, which is recorded instead",
                cik,
                recordedMonth,
                yearEnd.Month,
                yearEnd.Day
            );
            await identityManager.SetFiscalYearEnd(locked, yearEnd.Month, yearEnd.Day);
            await transaction.CommitAsync(cancellationToken);
        }
        return true;
    }

    private IQueryable<EquityIssuer> Departed(Guid id) =>
        issuerRepository.GetDepartedSecFilers().Where(issuer => issuer.Id == id);
}
