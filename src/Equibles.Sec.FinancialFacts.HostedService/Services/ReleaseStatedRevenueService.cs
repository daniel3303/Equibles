using System.Text;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Looks up, in the company's own stored releases, the fourth quarter of revenue of each year a reader would
/// show as first filed (<see cref="FirstFiledRevenueYears"/>). The years are found again on every sweep, so a
/// newly restated one needs no one to name it. Purely local, no model and no EDGAR.
/// </summary>
[Service]
public class ReleaseStatedRevenueService
{
    // As the reader takes it: a later release reports a later quarter.
    private const int ReleaseWindowDays = 130;

    private readonly EquityIssuerRepository _issuerRepository;
    private readonly FinancialFactRepository _factRepository;
    private readonly StatementFactRepository _statementFactRepository;
    private readonly FinancialConceptRepository _conceptRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly ReleaseStatedRevenueRepository _statedRepository;
    private readonly IFileManager _fileManager;

    public ReleaseStatedRevenueService(
        EquityIssuerRepository issuerRepository,
        FinancialFactRepository factRepository,
        StatementFactRepository statementFactRepository,
        FinancialConceptRepository conceptRepository,
        DocumentRepository documentRepository,
        ReleaseStatedRevenueRepository statedRepository,
        IFileManager fileManager
    )
    {
        _issuerRepository = issuerRepository;
        _factRepository = factRepository;
        _statementFactRepository = statementFactRepository;
        _conceptRepository = conceptRepository;
        _documentRepository = documentRepository;
        _statedRepository = statedRepository;
        _fileManager = fileManager;
    }

    /// <summary>
    /// The next issuers in id order, and those of them whose annual reports state a year of revenue at two
    /// figures: the others have no year to look up.
    /// </summary>
    public async Task<(List<Guid> Page, List<Guid> Restated)> NextIssuers(
        Guid after,
        int count,
        CancellationToken cancellationToken
    )
    {
        var page = await _issuerRepository
            .GetAll()
            .Where(issuer => issuer.Id.CompareTo(after) > 0)
            .OrderBy(issuer => issuer.Id)
            .Select(issuer => issuer.Id)
            .Take(count)
            .ToListAsync(cancellationToken);
        if (page.Count == 0)
            return (page, []);

        var tags = new[]
        {
            BankTopLine.RevenueAlias,
            BankTopLine.NetInterestIncomeAlias,
            BankTopLine.NoninterestIncomeAlias,
        }
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var refs) ? refs : []
            )
            .Select(concept => concept.Tag)
            .Distinct()
            .ToList();
        var conceptIds = await _conceptRepository
            .GetAll()
            .Where(concept => tags.Contains(concept.Tag))
            .Select(concept => concept.Id)
            .ToListAsync(cancellationToken);
        var restated = await _factRepository
            .GetByIssuerIds(page)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.DimensionsKey == ""
                && f.PeriodEnd >= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinAnnual)
                && (f.Form == DocumentType.TenK || f.Form == DocumentType.TenKa)
            )
            .GroupBy(f => new
            {
                f.EquityIssuerId,
                f.FinancialConceptId,
                f.Unit,
                f.PeriodStart,
                f.PeriodEnd,
            })
            .Where(year => year.Min(f => f.Value) != year.Max(f => f.Value))
            .Select(year => year.Key.EquityIssuerId)
            .Distinct()
            .ToListAsync(cancellationToken);
        return (page, restated);
    }

    /// <summary>Looks up the issuer's years that need it and returns how many it looked up.</summary>
    public async Task<int> LookUp(Guid issuerId, CancellationToken cancellationToken)
    {
        var ends = await FirstFiledRevenueYears.Load(
            _statementFactRepository,
            _conceptRepository,
            issuerId,
            cancellationToken
        );
        if (ends.Count == 0)
            return 0;

        var stored = await _statedRepository.GetByIssuerId(issuerId).ToListAsync(cancellationToken);
        var lookedUp = 0;
        foreach (var end in ends)
        {
            var until = end.AddDays(ReleaseWindowDays);
            var releases = await _documentRepository
                .GetEarningsReleasesByIssuerId(issuerId)
                .Where(release => release.ReportingDate > end && release.ReportingDate <= until)
                .OrderBy(release => release.ReportingDate)
                .ToListAsync(cancellationToken);
            var known = stored.Where(row => row.PeriodEnd == end).ToList();
            // A release without its text yet leaves the year for the next sweep.
            if (
                releases.Exists(release => release.LineCount == 0)
                || known is [{ Version: ReleaseStatedRevenue.CurrentVersion } row]
                    && row.Releases == releases.Count
            )
                continue;

            _statedRepository.Delete(known);
            _statedRepository.Add(await Read(issuerId, end, releases, cancellationToken));
            await _statedRepository.SaveChanges();
            lookedUp++;
        }
        return lookedUp;
    }

    private async Task<ReleaseStatedRevenue> Read(
        Guid issuerId,
        DateOnly end,
        List<Document> releases,
        CancellationToken cancellationToken
    )
    {
        var stated = new List<(Guid Document, ReleaseFourthQuarterRevenue Revenue)>();
        foreach (var release in releases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await _fileManager.GetContent(release.Content);
            var text = bytes is { Length: > 0 } ? Encoding.UTF8.GetString(bytes) : string.Empty;
            var revenue = ReleaseFourthQuarterReader.ReadRevenue(text, release.ReportingDate);
            if (
                revenue != null
                && Math.Abs(revenue.PeriodEnd.DayNumber - end.DayNumber)
                    <= ReleaseFourthQuarterRevenue.YearEndToleranceDays
            )
                stated.Add((release.Id, revenue));
        }

        var row = new ReleaseStatedRevenue
        {
            EquityIssuerId = issuerId,
            PeriodEnd = end,
            Version = ReleaseStatedRevenue.CurrentVersion,
            Releases = releases.Count,
        };
        // Two releases that differ state neither.
        if (
            ReleaseFourthQuarterRevenue.Single([.. stated.Select(one => one.Revenue)])
            is not { } first
        )
            return row;
        row.Quarter = first.Quarter;
        row.Year = first.Year;
        row.QuarterRounding = first.QuarterRounding;
        row.YearRounding = first.YearRounding;
        row.DocumentId = stated.First(one => ReferenceEquals(one.Revenue, first)).Document;
        row.SourceLine = first.SourceLine;
        row.SourceRow = first.SourceRow;
        return row;
    }
}
