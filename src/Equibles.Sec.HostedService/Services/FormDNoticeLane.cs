using System.Net;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.HostedService.Extensions;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Form D notices from every filer, read from EDGAR's daily index. A held issuer's notices also
/// arrive through its submissions feed; both paths dedupe on the accession number. A notice the
/// feed stored before filer CIKs and file numbers were read is read again once and enriched.
/// </summary>
public class FormDNoticeLane : IOfferingNoticeLane
{
    private readonly ISecEdgarClient _edgarClient;
    private readonly FormDFilingRepository _repository;
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly ErrorReporter _errorReporter;
    private readonly ILogger<FormDNoticeLane> _logger;

    public FormDNoticeLane(
        ISecEdgarClient edgarClient,
        FormDFilingRepository repository,
        EquiblesFinancialDbContext dbContext,
        ErrorReporter errorReporter,
        ILogger<FormDNoticeLane> logger
    )
    {
        _edgarClient = edgarClient;
        _repository = repository;
        _dbContext = dbContext;
        _errorReporter = errorReporter;
        _logger = logger;
    }

    public string Name => "FormD";

    public IReadOnlySet<string> EdgarForms { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Data.Models.DocumentType.FormD.DisplayName,
            Data.Models.DocumentType.FormDa.DisplayName,
        };

    // EDGAR accepted Form D as structured XML from 15 September 2008; earlier notices were on paper.
    public DateOnly EarliestDay => new(2008, 9, 15);

    // The full submission is small (no exhibits) and carries the SEC header with the file number.
    public int RequestsPerNotice => 1;

    public async Task<HashSet<string>> FilterSettled(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        var stored = await _repository
            .GetByAccessionNumbers(accessionNumbers)
            .Where(f => f.FilerCik != null)
            .Select(f => f.AccessionNumber)
            .ToListAsync(cancellationToken);
        return stored.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<EdgarDailyIndexEntry>> UnreadStored(
        int max,
        CancellationToken cancellationToken
    )
    {
        if (max <= 0)
            return [];

        // The issuer feed fetched these under its issuer's CIK, so EDGAR serves them there too.
        var rows = await _repository
            .GetUnread()
            .Where(f => f.Issuer.Cik != null)
            .OrderByDescending(f => f.FilingDate)
            .ThenByDescending(f => f.AccessionNumber)
            .Take(max)
            .Select(f => new
            {
                f.AccessionNumber,
                f.FilingDate,
                f.IsAmendment,
                f.Issuer.Cik,
            })
            .ToListAsync(cancellationToken);
        return rows.Select(row => new EdgarDailyIndexEntry
            {
                AccessionNumber = row.AccessionNumber,
                Cik = row.Cik,
                FormType = (
                    row.IsAmendment
                        ? Data.Models.DocumentType.FormDa
                        : Data.Models.DocumentType.FormD
                ).DisplayName,
                DateFiled = row.FilingDate,
                StatedFilingDate = row.FilingDate,
            })
            .ToList();
    }

    public async Task<OfferingNoticeOutcome> Stage(
        EdgarDailyIndexEntry entry,
        HeldIssuerCiks heldIssuers,
        CancellationToken cancellationToken
    )
    {
        var filing = entry.ToFilingData();
        string submission;
        try
        {
            submission = await _edgarClient.GetDocumentContent(
                entry.AccessionNumber,
                entry.Cik,
                cancellationToken
            );
        }
        // Only shutdown propagates: an HttpClient timeout is also an OperationCanceledException.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // A listed submission EDGAR does not serve never appears, so it must not hold its day.
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning(
                "Form D {AccessionNumber} (CIK {Cik}) is listed in the daily index but not served; skipped",
                entry.AccessionNumber,
                entry.Cik
            );
            return await SetAsideUnreadable(entry, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not fetch Form D {AccessionNumber} (CIK {Cik}); its day is read again",
                entry.AccessionNumber,
                entry.Cik
            );
            return OfferingNoticeOutcome.Transient;
        }

        if (string.IsNullOrWhiteSpace(submission))
            return OfferingNoticeOutcome.Transient;

        var root = await EdgarXmlSubmissionParser.TryParseSubmission(
            submission,
            filing,
            companyTicker: null,
            "Form D",
            "FormD.Sweep",
            _logger,
            _errorReporter
        );
        if (root == null)
            return await SetAsideUnreadable(entry, cancellationToken);

        var parsed = FormDFilingProcessor.ParseEntity(root, companyId: null, filing);
        if (parsed == null)
            return await SetAsideUnreadable(entry, cancellationToken);

        FormDFilingProcessor.SetFileNumber(parsed, SecSubmissionHeader.FileNumber(submission));

        // The issuer feed stored this notice before the filer CIK and file number were read:
        // enrich that row in place, keeping its issuer link and everything else it holds.
        var existing = await _repository
            .GetByAccessionNumber(entry.AccessionNumber)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing != null)
        {
            existing.FilerCik = parsed.FilerCik;
            FormDFilingProcessor.SetFileNumber(existing, parsed.FileNumber);
            return OfferingNoticeOutcome.Stored;
        }

        parsed.EquityIssuerId = heldIssuers.Find(parsed.FilerCik);
        _repository.Add(parsed);
        return OfferingNoticeOutcome.Stored;
    }

    // A stored notice EDGAR no longer serves readably keeps the CIK it was listed under as its filer,
    // so it is not asked for again; it joins no chain and stays its own latest notice.
    private async Task<OfferingNoticeOutcome> SetAsideUnreadable(
        EdgarDailyIndexEntry entry,
        CancellationToken cancellationToken
    )
    {
        var stored = await _repository
            .GetUnread()
            .Where(f => f.AccessionNumber == entry.AccessionNumber)
            .FirstOrDefaultAsync(cancellationToken);
        if (stored == null || CikNormalizer.Canonicalize(entry.Cik) is not { } cik)
            return OfferingNoticeOutcome.Skipped;

        stored.FilerCik = cik;
        return OfferingNoticeOutcome.Stored;
    }

    public async Task<bool> Commit(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        if (!await OfferingNoticeCommit.TrySave(_dbContext, cancellationToken))
            return false;

        var fileNumbers = await _repository
            .GetByAccessionNumbers(accessionNumbers)
            .Where(f => f.FileNumber != null)
            .Select(f => f.FileNumber)
            .Distinct()
            .ToListAsync(cancellationToken);
        await OfferingNoticeChains.RecomputeFormD(_repository, fileNumbers, cancellationToken);
        _dbContext.ChangeTracker.Clear();
        return true;
    }

    public async Task<int> LinkHeldIssuers(
        HeldIssuerCiks heldIssuers,
        CancellationToken cancellationToken
    )
    {
        if (heldIssuers.Ciks.Count == 0)
            return 0;

        var unlinked = await _repository
            .GetUnlinkedByFilerCiks([.. heldIssuers.Ciks])
            .ToListAsync(cancellationToken);
        foreach (var filing in unlinked)
            filing.EquityIssuerId = heldIssuers.Find(filing.FilerCik);

        await _repository.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        return unlinked.Count;
    }
}
