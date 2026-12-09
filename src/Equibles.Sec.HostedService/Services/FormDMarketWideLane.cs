using System.Text;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Form D and D/A from every EDGAR filer, beside the issuer-feed processor that reads held
/// issuers' notices; both store one row per accession, so whichever reads a notice first owns it.
/// A notice the issuer feed stored before filer CIKs were kept is re-read once, ahead of history,
/// to complete its filer CIK and file number, never re-attributed.
/// </summary>
[Service]
public class FormDMarketWideLane : MarketWideOfferingLane
{
    private readonly FormDFilingRepository _repository;

    public FormDMarketWideLane(
        ISecEdgarClient edgarClient,
        EquiblesFinancialDbContext dbContext,
        FormDFilingRepository repository,
        ILogger<FormDMarketWideLane> logger
    )
        : base(edgarClient, dbContext, logger)
    {
        _repository = repository;
    }

    public override string Name => "FormDMarketWide";

    // EDGAR has accepted Form D only as XML since the electronic filing mandate of September 2008.
    public override DateOnly HistoryStart => new(2008, 9, 15);

    // "D" also matches DEF 14A and its kin; Reads keeps D and D/A.
    public override IReadOnlyCollection<string> IndexPrefixes { get; } = ["D"];

    public override bool Reads(DocumentType form) =>
        form == DocumentType.FormD || form == DocumentType.FormDa;

    public override async Task<HashSet<string>> CompleteAccessions(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        // A row without a file number is read again when its day comes round: the stored-row pass
        // leaves it so when EDGAR cannot serve it from the issuer's own folders.
        var complete = await _repository
            .GetByAccessionNumbers(accessionNumbers)
            .Where(filing => filing.FilerCik != null && filing.FileNumber != null)
            .Select(filing => filing.AccessionNumber)
            .ToListAsync(cancellationToken);
        return complete.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public override async Task<OfferingReadStatus> Read(
        IReadOnlyList<EdgarDailyIndexEntry> rows,
        HeldIssuerCiks held,
        CancellationToken cancellationToken
    )
    {
        var entry = rows[0];
        var (notice, header, failure) = await Fetch(
            entry.Cik,
            entry.AccessionNumber,
            entry.FormType,
            entry.DateFiled,
            cancellationToken
        );
        if (failure != null)
            return failure.Value;
        if (notice == null)
        {
            Logger.LogWarning(
                "Form D {Accession} has no readable offering data",
                entry.AccessionNumber
            );
            return OfferingReadStatus.Unreadable;
        }

        var stored = await _repository
            .GetByAccessionNumber(entry.AccessionNumber)
            .FirstOrDefaultAsync(cancellationToken);
        if (stored != null)
        {
            stored.FilerCik = notice.FilerCik;
            stored.FileNumber = notice.FileNumber;
            await OfferingNoticeChain.Stage(_repository, stored, cancellationToken);
            return await SaveStaged(cancellationToken);
        }

        notice.EquityIssuerId = ResolveIssuer(
            held,
            notice.FilerCik,
            header.Filers.Select(filer => filer.Cik).Concat(rows.Select(row => row.Cik))
        );
        await OfferingNoticeChain.Stage(_repository, notice, cancellationToken);
        _repository.Add(notice);
        return await SaveStaged(cancellationToken);
    }

    /// <summary>
    /// The issuer feed stored notices before filer CIKs and file numbers were kept, and each such
    /// notice stands alone, so a D and its D/A would both be served. They are read newest first
    /// ahead of history, which may not reach their day for weeks; one EDGAR serves under none of
    /// its issuer's CIKs is marked read and left without a file number for its day to read again.
    /// </summary>
    public override async Task<StoredNoticeCompletion> CompleteStored(
        int budget,
        CancellationToken cancellationToken
    )
    {
        var incomplete = _repository
            .GetAll()
            .Where(filing =>
                filing.FilerCik == null
                && filing.EquityIssuerId != null
                && filing.Issuer.Cik != null
            );
        if (budget <= 0)
            return new StoredNoticeCompletion(
                0,
                await incomplete.AnyAsync(cancellationToken),
                false
            );

        var pending = await incomplete
            .OrderByDescending(filing => filing.FilingDate)
            .ThenByDescending(filing => filing.AccessionNumber)
            .Select(filing => new
            {
                filing.Id,
                filing.AccessionNumber,
                filing.FilingDate,
                filing.IsAmendment,
                IssuerCik = filing.Issuer.Cik,
                filing.Issuer.SecondaryCiks,
            })
            .Take(budget + 1)
            .ToListAsync(cancellationToken);

        var read = 0;
        foreach (var row in pending.Take(budget))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The feed reads a notice filed under any of the issuer's CIKs, and EDGAR files it only
            // in the folders of the CIKs that filed it.
            string servedCik = null;
            FormDFiling notice = null;
            SecSubmissionFilers header = null;
            foreach (
                var cik in new[] { row.IssuerCik }
                    .Concat(row.SecondaryCiks ?? [])
                    .Select(cik => cik?.TrimStart('0'))
                    .Where(cik => !string.IsNullOrEmpty(cik))
                    .Distinct()
            )
            {
                var (served, readHeader, failure) = await Fetch(
                    cik,
                    row.AccessionNumber,
                    row.IsAmendment
                        ? DocumentType.FormDa.DisplayName
                        : DocumentType.FormD.DisplayName,
                    row.FilingDate,
                    cancellationToken
                );
                if (failure == OfferingReadStatus.Outage)
                    return new StoredNoticeCompletion(read, true, true);
                if (failure != null)
                    continue;

                (servedCik, notice, header) = (cik, served, readHeader);
                break;
            }

            var stored = await _repository
                .GetAll()
                .FirstAsync(filing => filing.Id == row.Id, cancellationToken);
            // A served notice keeps the filer it states; one EDGAR never served is marked read with
            // its issuer's CIK and no file number, so this pass moves on and its day reads it again.
            stored.FilerCik =
                notice?.FilerCik
                ?? CrowdfundingOfferingRepository.PaddedCik(servedCik ?? row.IssuerCik);
            stored.FileNumber = notice?.FileNumber;
            if (notice == null && header != null)
                FormDFilingProcessor.ApplyHeader(stored, header);

            await OfferingNoticeChain.Stage(_repository, stored, cancellationToken);
            await SaveStaged(cancellationToken);
            read++;
        }

        return new StoredNoticeCompletion(read, pending.Count > budget, false);
    }

    // The submission's notice with its header, or the status that ends the read; the notice is null
    // when the submission carries no readable offering data.
    private async Task<(
        FormDFiling Notice,
        SecSubmissionFilers Header,
        OfferingReadStatus? Failure
    )> Fetch(
        string cik,
        string accessionNumber,
        string form,
        DateOnly indexDay,
        CancellationToken cancellationToken
    )
    {
        var (bytes, failure) = await FetchFile(
            cik,
            accessionNumber,
            $"{accessionNumber}.txt",
            cancellationToken
        );
        if (failure != null)
            return (null, null, failure);

        var header = SecSubmissionFilers.Parse(Encoding.UTF8.GetString(bytes));
        var root = ParseXml(bytes, accessionNumber);
        var filing = new FilingData
        {
            Cik = cik,
            AccessionNumber = accessionNumber,
            FilingDate = header.FilingDate ?? indexDay,
            ReportDate = header.FilingDate ?? indexDay,
            Form = form,
        };
        var notice = root == null ? null : FormDFilingProcessor.ParseEntity(root, null, filing);
        if (notice != null)
            FormDFilingProcessor.ApplyHeader(notice, header);
        return (notice, header, null);
    }

    protected override async Task<int> LinkBatch(
        IReadOnlyCollection<string> paddedCiks,
        HeldIssuerCiks held,
        CancellationToken cancellationToken
    )
    {
        var ciks = paddedCiks.ToList();
        var unlinked = await _repository
            .GetAll()
            .Where(filing => filing.EquityIssuerId == null && ciks.Contains(filing.FilerCik))
            .ToListAsync(cancellationToken);
        foreach (var filing in unlinked)
            filing.EquityIssuerId = held.Resolve(filing.FilerCik);

        if (unlinked.Count > 0)
            await _repository.SaveChanges();
        return unlinked.Count(filing => filing.EquityIssuerId != null);
    }
}
