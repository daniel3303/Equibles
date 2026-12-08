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
/// A notice the issuer feed stored before filer CIKs were kept is re-read once to complete its
/// filer CIK and file number, never re-attributed.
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
        var complete = await _repository
            .GetByAccessionNumbers(accessionNumbers)
            .Where(filing => filing.FilerCik != null)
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
        var (bytes, failure) = await FetchFile(
            entry.Cik,
            entry.AccessionNumber,
            $"{entry.AccessionNumber}.txt",
            cancellationToken
        );
        if (failure != null)
            return failure.Value;

        var content = Encoding.UTF8.GetString(bytes);
        var header = SecSubmissionFilers.Parse(content);
        var root = ParseXml(bytes, entry.AccessionNumber);
        var filing = new FilingData
        {
            Cik = entry.Cik,
            AccessionNumber = entry.AccessionNumber,
            FilingDate = header.FilingDate ?? entry.DateFiled,
            ReportDate = header.FilingDate ?? entry.DateFiled,
            Form = entry.FormType,
        };
        var notice = root == null ? null : FormDFilingProcessor.ParseEntity(root, null, filing);
        if (notice == null)
        {
            Logger.LogWarning(
                "Form D {Accession} has no readable offering data",
                entry.AccessionNumber
            );
            return OfferingReadStatus.Unreadable;
        }

        FormDFilingProcessor.ApplyHeader(notice, header);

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
