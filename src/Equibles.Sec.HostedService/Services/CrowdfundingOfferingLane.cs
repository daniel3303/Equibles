using System.Text;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Regulation Crowdfunding notices (Form C and its family) from every EDGAR filer. Each notice is
/// read from its <c>primary_doc.xml</c> plus its <c>.hdr.sgml</c> header, the only place an
/// original C states the file number that chains its amendments, updates and annual reports.
/// </summary>
[Service]
public class CrowdfundingOfferingLane : MarketWideOfferingLane
{
    private const string PrimaryDocument = "primary_doc.xml";

    private readonly CrowdfundingOfferingRepository _repository;

    public CrowdfundingOfferingLane(
        ISecEdgarClient edgarClient,
        EquiblesFinancialDbContext dbContext,
        CrowdfundingOfferingRepository repository,
        ILogger<CrowdfundingOfferingLane> logger
    )
        : base(edgarClient, dbContext, logger)
    {
        _repository = repository;
    }

    public override string Name => "CrowdfundingOfferings";

    // Regulation Crowdfunding took effect on 16 May 2016; EDGAR holds no Form C before it.
    public override DateOnly HistoryStart => new(2016, 5, 16);

    // Every family form starts with "C"; Reads keeps the exact ones.
    public override IReadOnlyCollection<string> IndexPrefixes { get; } = ["C"];

    public override bool Reads(DocumentType form) =>
        form != null && CrowdfundingOfferingRepository.AllForms.Contains(form);

    public override async Task<HashSet<string>> CompleteAccessions(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        var stored = await _repository
            .GetByAccessionNumbers(accessionNumbers)
            .Select(offering => offering.AccessionNumber)
            .ToListAsync(cancellationToken);
        return stored.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public override async Task<OfferingReadStatus> Read(
        IReadOnlyList<EdgarDailyIndexEntry> rows,
        HeldIssuerCiks held,
        CancellationToken cancellationToken
    )
    {
        var entry = rows[0];
        var (xml, xmlFailure) = await FetchFile(
            entry.Cik,
            entry.AccessionNumber,
            PrimaryDocument,
            cancellationToken
        );
        if (xmlFailure != null)
            return xmlFailure.Value;

        var (header, headerFailure) = await FetchFile(
            entry.Cik,
            entry.AccessionNumber,
            $"{entry.AccessionNumber}.hdr.sgml",
            cancellationToken
        );
        if (headerFailure == OfferingReadStatus.Outage)
            return OfferingReadStatus.Outage;

        var root = ParseXml(xml, entry.AccessionNumber);
        var offering = CrowdfundingNoticeParser.Parse(
            root,
            header == null ? null : SecSubmissionFilers.Parse(Encoding.UTF8.GetString(header)),
            entry.AccessionNumber,
            entry.Cik,
            entry.FormType,
            entry.DateFiled
        );
        if (offering == null)
        {
            Logger.LogWarning(
                "Crowdfunding notice {Accession} ({Form}) has no readable Form C document",
                entry.AccessionNumber,
                entry.FormType
            );
            return OfferingReadStatus.Unreadable;
        }

        offering.EquityIssuerId = ResolveIssuer(
            held,
            offering.FilerCik,
            rows.Select(row => row.Cik)
        );
        await OfferingNoticeChain.Stage(_repository, offering, cancellationToken);
        _repository.Add(offering);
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
            .Where(offering => offering.EquityIssuerId == null && ciks.Contains(offering.FilerCik))
            .ToListAsync(cancellationToken);
        foreach (var offering in unlinked)
            offering.EquityIssuerId = held.Resolve(offering.FilerCik);

        if (unlinked.Count > 0)
            await _repository.SaveChanges();
        return unlinked.Count(offering => offering.EquityIssuerId != null);
    }
}
