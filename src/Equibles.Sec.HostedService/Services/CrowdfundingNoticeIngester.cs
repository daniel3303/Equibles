using System.Text;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.Repositories;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Reads one Regulation Crowdfunding notice from EDGAR and stages it for saving. A Form C
/// submission bundles the offering documents (often megabytes of PDF), so only its primary XML and
/// its SEC header are fetched: the XML holds the notice, and the header holds the offering's file
/// number, which an original Form C states nowhere else.
/// </summary>
public class CrowdfundingNoticeIngester
{
    private const string PrimaryDocument = "primary_doc.xml";

    private readonly ISecEdgarClient _edgarClient;
    private readonly CrowdfundingOfferingRepository _repository;
    private readonly ErrorReporter _errorReporter;
    private readonly ILogger<CrowdfundingNoticeIngester> _logger;

    public CrowdfundingNoticeIngester(
        ISecEdgarClient edgarClient,
        CrowdfundingOfferingRepository repository,
        ErrorReporter errorReporter,
        ILogger<CrowdfundingNoticeIngester> logger
    )
    {
        _edgarClient = edgarClient;
        _repository = repository;
        _errorReporter = errorReporter;
        _logger = logger;
    }

    /// <summary>The EDGAR requests one notice costs: its primary XML and its header.</summary>
    public const int RequestsPerNotice = 2;

    /// <summary>
    /// Fetches, parses and stages the notice (the caller saves). <paramref name="issuerId"/> is set
    /// only when the filer is an issuer the platform holds.
    /// </summary>
    public async Task<OfferingNoticeOutcome> Stage(
        FilingData filing,
        Guid? issuerId,
        CancellationToken cancellationToken
    )
    {
        var formType = DocumentType.FromDisplayName(filing.Form);
        if (formType == null || !CrowdfundingNoticeParser.Forms.Contains(formType))
            return OfferingNoticeOutcome.Skipped;

        string xml;
        string header;
        try
        {
            xml = Decode(
                await _edgarClient.GetDocumentFileBytes(
                    filing.Cik,
                    filing.AccessionNumber,
                    PrimaryDocument,
                    cancellationToken
                )
            );
            header = Decode(
                await _edgarClient.GetDocumentFileBytes(
                    filing.Cik,
                    filing.AccessionNumber,
                    $"{filing.AccessionNumber}.hdr.sgml",
                    cancellationToken
                )
            );
        }
        // Only shutdown propagates: an HttpClient timeout is also an OperationCanceledException.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not fetch crowdfunding notice {AccessionNumber} (CIK {Cik}); its day is read again",
                filing.AccessionNumber,
                filing.Cik
            );
            return OfferingNoticeOutcome.Transient;
        }

        if (string.IsNullOrWhiteSpace(xml))
        {
            _logger.LogWarning(
                "Crowdfunding notice {AccessionNumber} has no primary XML; skipped",
                filing.AccessionNumber
            );
            return OfferingNoticeOutcome.Skipped;
        }

        var root = await EdgarXmlSubmissionParser.TryParseSubmission(
            xml,
            filing,
            companyTicker: null,
            "Form C",
            "FormC.ParseXml",
            _logger,
            _errorReporter
        );
        if (root == null)
            return OfferingNoticeOutcome.Skipped;

        var notice = CrowdfundingNoticeParser.Parse(
            root,
            formType,
            filing,
            SecSubmissionHeader.FileNumber(header)
        );
        if (notice == null)
        {
            _logger.LogWarning(
                "Crowdfunding notice {AccessionNumber} has no form data; skipped",
                filing.AccessionNumber
            );
            return OfferingNoticeOutcome.Skipped;
        }

        notice.EquityIssuerId = issuerId;
        _repository.Add(notice);
        return OfferingNoticeOutcome.Stored;
    }

    private static string Decode(byte[] bytes) =>
        bytes is { Length: > 0 } ? Encoding.UTF8.GetString(bytes).TrimStart('﻿') : null;
}
